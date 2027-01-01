using coppercli.Core.GCode;
using coppercli.Core.GCode.GCodeCommands;
using coppercli.Core.Settings;
using coppercli.Core.Util;
using static coppercli.Core.Util.GrblProtocol;
using static coppercli.Core.GCode.GCodeNumbers;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace coppercli.Core.Communication
{
    public class Machine : IMachine
    {
        /// <summary>
        /// What the machine is being driven to do. A guard against a disconnected machine
        /// reads <see cref="Connected"/> instead; there is no mode for that.
        /// </summary>
        public enum OperatingMode
        {
            /// <summary>Accepting individual commands.</summary>
            Manual,

            SendFile,

            /// <summary>A probe is running and the reply is outstanding.</summary>
            Probe
        }

        public event Action<Vector3, bool> ProbeFinished;
        public event Action<string> NonFatalException;
        public event Action<string> Info;
        public event Action<string> LineReceived;
        public event Action<string> StatusReceived;
        public event Action<string> LineSent;
        public event Action ConnectionStateChanged;
        public event Action PositionUpdateReceived;
        public event Action StatusChanged;
        public event Action DistanceModeChanged;
        public event Action UnitChanged;
        public event Action PlaneChanged;
        public event Action PinStateChanged;
        public event Action OperatingModeChanged;
        public event Action FileChanged;
        public event Action FilePositionChanged;
        public event Action OverrideChanged;

        private static readonly Regex GCodeSplitter = new Regex(@"([GZ])\s*(\-?\d+\.?\d*)", RegexOptions.Compiled);
        private static readonly Regex StatusEx = new Regex(@"(?<=[<|])(\w+):?([^|>]*)?(?=[|>])", RegexOptions.Compiled);
        private static readonly Regex SettingEx = new Regex(@"^\$(\d{1,9})=(-?\d*\.?\d+)$", RegexOptions.Compiled);
        private static readonly Regex ProbeEx = new Regex(@"\[PRB:(?'Pos'\-?[0-9\.]*(?:,\-?[0-9\.]*)+):(?'Success'0|1)\]", RegexOptions.Compiled);
        private static readonly Regex StartupRegex = new Regex(
            "grbl v?([0-9])\\.([0-9])([a-z])", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Vector3 is a 24-byte struct, so one assignment is several machine words and a
        // reader on another thread can catch it half-updated: X and Y from the new status
        // report, Z from the old. These values decide where the next move goes, so every
        // read of them takes _positionLock.
        private readonly object _positionLock = new object();
        private Vector3 _machinePosition = new Vector3();
        private Vector3 _workOffset = new Vector3();
        private Vector3 _lastProbePosMachine;

        public Vector3 MachinePosition
        {
            get { lock (_positionLock) { return _machinePosition; } }
            private set { lock (_positionLock) { _machinePosition = value; } }
        }

        public Vector3 WorkOffset
        {
            get { lock (_positionLock) { return _workOffset; } }
            private set { lock (_positionLock) { _workOffset = value; } }
        }

        /// <summary>Machine position minus work offset, taken under one lock so the two
        /// cannot come from different status reports.</summary>
        public Vector3 WorkPosition
        {
            get { lock (_positionLock) { return _machinePosition - _workOffset; } }
        }

        public Vector3 LastProbePosMachine
        {
            get { lock (_positionLock) { return _lastProbePosMachine; } }
            private set { lock (_positionLock) { _lastProbePosMachine = value; } }
        }

        public int FeedOverride { get; private set; } = Constants.OverrideDefaultPercent;
        public int RapidOverride { get; private set; } = Constants.OverrideDefaultPercent;

        /// <summary>GRBL's settings by number ($110 is 110), as GRBL last listed them.</summary>
        private readonly ConcurrentDictionary<int, double> _grblSettings = new();

        /// <inheritdoc/>
        public Vector3? TopSpeeds =>
            _grblSettings.TryGetValue(SettingMaxRateX, out double x) && x > 0
            && _grblSettings.TryGetValue(SettingMaxRateY, out double y) && y > 0
            && _grblSettings.TryGetValue(SettingMaxRateZ, out double z) && z > 0
                ? new Vector3(x, y, z)
                : null;
        public int SpindleOverride { get; private set; } = Constants.OverrideDefaultPercent;

        /// <inheritdoc/>
        public bool PinStateProbe { get; private set; } = false;
        public bool PinStateLimitX { get; private set; } = false;
        public bool PinStateLimitY { get; private set; } = false;
        public bool PinStateLimitZ { get; private set; } = false;

        /// <summary>
        /// True when the machine has homed since it connected and GRBL has not lost the
        /// position since; only MachineWait.HomeAsync sets it true, and connecting,
        /// disconnecting, an alarm, GRBL's message asking to be unlocked, or a restart
        /// coppercli did not cause clears it. A soft reset coppercli sends leaves it set,
        /// because GRBL keeps its position through one unless the axes were moving, in which
        /// case GRBL prints ALARM:3 first.
        /// </summary>
        public bool IsHomed
        {
            get => Volatile.Read(ref _homedState) != (int)HomedState.NotHomed;
            set => Volatile.Write(ref _homedState, (int)(value ? HomedState.Homed : HomedState.NotHomed));
        }

        /// <inheritdoc/>
        public bool StoppedWhileCutting =>
            Volatile.Read(ref _homedState) == (int)HomedState.HomedThenStoppedWhileCutting;

        /// <inheritdoc/>
        public void NoteStoppedWhileCutting() =>
            Interlocked.CompareExchange(
                ref _homedState, (int)HomedState.HomedThenStoppedWhileCutting, (int)HomedState.Homed);

        /// <summary>
        /// IsHomed and StoppedWhileCutting in one field, so the serial thread clearing IsHomed
        /// and a run noting a stop cannot leave a stop recorded on a machine that is not homed.
        /// </summary>
        private enum HomedState { NotHomed, Homed, HomedThenStoppedWhileCutting }

        private int _homedState;

        /// <summary>How many MachineWait.HomeAsync calls are running.</summary>
        private int _homingCycles;

        /// <summary>
        /// True while MachineWait.HomeAsync is running. That method is the only caller of
        /// BeginHoming, so homing by any other route leaves this false.
        /// </summary>
        public bool IsHoming => Volatile.Read(ref _homingCycles) > 0;

        public void BeginHoming() => Interlocked.Increment(ref _homingCycles);

        public void EndHoming() => Interlocked.Decrement(ref _homingCycles);

        private long _statusReportCount;

        /// <summary>
        /// Monotonic count of status reports, so a caller can separate GRBL still
        /// answering from GRBL gone quiet without reading a clock.
        /// </summary>
        public long StatusReportCount => Interlocked.Read(ref _statusReportCount);

        public double FeedRateRealtime { get; private set; } = 0;
        public double SpindleSpeedRealtime { get; private set; } = 0;

        public double CurrentTLO { get; private set; } = 0;

        private Vector3 _g54Offset;

        /// <summary>
        /// The G54 offset as GRBL last reported it for $#, not the combined WCO in the
        /// status report (<see cref="WorkOffset"/> is G54 plus G92 plus tool length
        /// offset). A G10 L2 P1 write starts from this value, or the other two shift the
        /// origin.
        /// </summary>
        public Vector3 G54Offset
        {
            get { lock (_positionLock) { return _g54Offset; } }
            private set { lock (_positionLock) { _g54Offset = value; } }
        }

        private ReadOnlyCollection<bool> _pauselines = new ReadOnlyCollection<bool>(new bool[0]);
        public ReadOnlyCollection<bool> PauseLines
        {
            get { return _pauselines; }
            private set { _pauselines = value; }
        }

        private ReadOnlyCollection<string> _file = new ReadOnlyCollection<string>(new string[0]);
        public ReadOnlyCollection<string> File
        {
            get { return _file; }
            private set
            {
                _file = value;
                FilePosition = 0;
                RaiseEvent(FileChanged);
            }
        }

        private int _filePosition = 0;
        public int FilePosition
        {
            get { return _filePosition; }
            private set { _filePosition = value; }
        }

        private int _mode = (int)OperatingMode.Manual;

        /// <summary>
        /// Written by a controller and read from the request threads that refuse a jog
        /// mid-probe, so reads and writes here are atomic.
        /// </summary>
        public OperatingMode Mode
        {
            get { return (OperatingMode)Volatile.Read(ref _mode); }
            private set
            {
                if (Interlocked.Exchange(ref _mode, (int)value) == (int)value)
                {
                    return;
                }

                RaiseEvent(OperatingModeChanged);
            }
        }

        /// <summary>
        /// GRBL's state word and its substate, held as one value. Stored separately they
        /// tear across a write, and a reader landing between the two stores would see a
        /// pair the machine was never in: "Door" with substate "0" is the one pair that
        /// permits a cycle start.
        /// </summary>
        private sealed record StatusReading(string Word, string SubState);

        /// <inheritdoc cref="StatusReading"/>
        private StatusReading _state = new(StatusDisconnected, string.Empty);

        /// <summary>Written by the receive thread and read by the runs.</summary>
        private GrblAlarm _alarm;

        /// <inheritdoc/>
        public GrblAlarm Alarm => Volatile.Read(ref _alarm);

        private long _lastStateClearAttemptMs;
        private const int StateClearIntervalMs = 500;

        /// <summary>
        /// When true, an alarm is cleared automatically while in Manual mode; a door hold
        /// never is, because only the operator may release it. Enable only in menus that
        /// display status (MainMenu, JogMenu).
        /// </summary>
        public bool EnableAutoStateClear { get; set; } = false;

        public string Status
        {
            get { return Volatile.Read(ref _state).Word; }
            private set { SetStatus(value, string.Empty); }
        }

        /// <inheritdoc/>
        public string StatusSubState => Volatile.Read(ref _state).SubState;

        /// <summary>
        /// Closing the door moves GRBL from Door:1 to Door:0 without changing the state
        /// word, so a comparison on the word alone would leave every screen showing an
        /// open door.
        /// </summary>
        private void SetStatus(string state, string subState)
        {
            var current = Volatile.Read(ref _state);
            if (current.Word == state && current.SubState == subState)
            {
                return;
            }

            // Cleared before the new state is published, so no reader sees a machine out of
            // alarm that still names one.
            if (current.Word == StatusAlarm && state != StatusAlarm)
            {
                Volatile.Write(ref _alarm, null);
            }

            Volatile.Write(ref _state, new StatusReading(state, subState));
            RaiseEvent(StatusChanged);
        }

        private ParseDistanceMode _distanceMode = ParseDistanceMode.Absolute;
        public ParseDistanceMode DistanceMode
        {
            get { return _distanceMode; }
            private set
            {
                if (_distanceMode == value)
                {
                    return;
                }
                _distanceMode = value;
                RaiseEvent(DistanceModeChanged);
            }
        }

        private ParseUnit _unit = ParseUnit.Metric;
        public ParseUnit Unit
        {
            get { return _unit; }
            private set
            {
                if (_unit == value)
                {
                    return;
                }
                _unit = value;
                RaiseEvent(UnitChanged);
            }
        }

        private ArcPlane _plane = ArcPlane.XY;
        public ArcPlane Plane
        {
            get { return _plane; }
            private set
            {
                if (_plane == value)
                {
                    return;
                }
                _plane = value;
                RaiseEvent(PlaneChanged);
            }
        }

        private bool _connected = false;
        public bool Connected
        {
            get { return _connected; }
            private set
            {
                if (value == _connected)
                {
                    return;
                }

                _connected = value;

                if (!Connected)
                {
                    // Back to the default mode, so a link that drops mid-stream does not
                    // leave the next connection still in SendFile.
                    Mode = OperatingMode.Manual;
                }

                RaiseEvent(ConnectionStateChanged);
            }
        }

        /// <summary>
        /// Bytes GRBL is holding: each line in <see cref="Sent"/> plus its newline. Summed on
        /// every read so it cannot disagree with that queue; the send gate relies on it to
        /// keep from overrunning GRBL's receive buffer.
        /// </summary>
        public int BufferState
        {
            get
            {
                int bytes = 0;
                foreach (PendingLine outstanding in Sent)
                {
                    bytes += outstanding.Text.Length + 1;
                }
                return bytes;
            }
        }

        private Stream Connection;
        private Thread WorkerThread;
        private TcpClient ClientEthernet;
        private StreamWriter Log;
        private MachineSettings _settings;

        public MachineSettings Settings
        {
            get { return _settings; }
            set { _settings = value; }
        }

        private void RecordLog(string message)
        {
            // Snapshot: Disconnect closes and nulls this from another thread, and
            // writing to the closed writer would kill the serial worker.
            var log = Log;

            if (log == null)
            {
                return;
            }

            try
            {
                log.WriteLine(message);
            }
            catch (ObjectDisposedException)
            {
                // Raced with Disconnect. The traffic log is a diagnostic; losing a
                // line from it must never take the connection down.
            }
            catch (IOException)
            {
            }
        }

        public Machine(MachineSettings settings = null)
        {
            _settings = settings ?? new MachineSettings();
        }

        /// <summary>
        /// A line on its way to GRBL, or waiting for GRBL's answer, together with whoever
        /// asked for that answer. The waiter travels with the line, so an answer is matched
        /// by order; matching by text cannot tell two identical lines apart, and a line GRBL
        /// abandons would hand its answer to the next one.
        /// </summary>
        private sealed record PendingLine(string Text, TaskCompletionSource<GrblReply> Waiter);

        // ConcurrentQueue, not Queue.Synchronized: that makes each call atomic but not a
        // Peek-then-Dequeue sequence, and another thread draining the queue between the two
        // throws on the serial worker.

        /// <summary>
        /// Lines GRBL has been sent and not yet answered. An entry leaves when GRBL answers
        /// it or when <see cref="AbandonOutstanding"/> drops it, so this matches what is
        /// outstanding on the machine.
        /// </summary>
        private readonly ConcurrentQueue<PendingLine> Sent = new();
        private readonly ConcurrentQueue<PendingLine> ToSend = new();
        private readonly ConcurrentQueue<char> ToSendPriority = new();

        /// <summary>
        /// When lines may go to GRBL again after a soft reset, on Environment.TickCount64; 0
        /// when they may go now. GRBL clears its receive buffer as it restarts, so a line
        /// sent before it is back is lost without an answer. Its banner ends the wait early;
        /// the deadline covers a banner that never arrives.
        /// </summary>
        private long _linesHeldUntilMs;

        private bool LinesHeld => Environment.TickCount64 < Volatile.Read(ref _linesHeldUntilMs);

        /// <summary>The oldest line GRBL owes an answer for, or null where it answered a line
        /// nobody sent.</summary>
        private PendingLine TakeOutstanding()
        {
            return Sent.TryDequeue(out PendingLine settled) ? settled : null;
        }

        private void AnswerOldest(GrblReply reply) => TakeOutstanding()?.Waiter?.TrySetResult(reply);

        /// <summary>
        /// Empties a queue of lines GRBL will not answer, telling anyone waiting on one.
        /// Clearing the queue without that would leave them waiting out their timeout.
        /// </summary>
        private static void Abandon(ConcurrentQueue<PendingLine> queue)
        {
            while (queue.TryDequeue(out PendingLine abandoned))
            {
                abandoned.Waiter?.TrySetResult(GrblReply.Abandoned);
            }
        }

        /// <summary>
        /// Drops every line GRBL has not answered, sent or not. Called wherever GRBL stops
        /// without answering: a soft reset or a dropped link.
        /// </summary>
        private void AbandonOutstanding()
        {
            Abandon(ToSend);
            Abandon(Sent);
        }

        /// <inheritdoc/>
        public async Task<GrblReply> SendAsync(string line, int timeoutMs, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();

            var waiter = new TaskCompletionSource<GrblReply>(TaskCreationOptions.RunContinuationsAsynchronously);

            if (!QueueLine(line, waiter))
            {
                return GrblReply.NotSent;
            }

            try
            {
                return await waiter.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Settling the waiter withdraws the line if it has not gone out: the worker
                // skips a line whose answer is already settled.
                waiter.TrySetResult(GrblReply.NoAnswer);
                return GrblReply.NoAnswer;
            }
            catch (OperationCanceledException)
            {
                waiter.TrySetResult(GrblReply.NoAnswer);
                throw;
            }
        }

        private void Work()
        {
            try
            {
                var reader = new BoundedLineReader(new StreamReader(Connection), Constants.MaxReceivedLineLength);
                StreamWriter writer = new StreamWriter(Connection);

                int StatusPollInterval = _settings.StatusPollInterval;
                int ControllerBufferSize = _settings.ControllerBufferSize;

                TimeSpan WaitTime = TimeSpan.FromMilliseconds(0.5);

                // Monotonic: a DST shift or NTP step must not stall status polling for
                // an hour, nor expire every deadline at once.
                var RunTime = System.Diagnostics.Stopwatch.StartNew();
                long LastStatusPollMs = Constants.FirstStatusPollDelayMs;
                long LastFilePosUpdateMs = 0;
                bool filePosChanged = false;

                void SendLineToGrbl(PendingLine pending)
                {
                    string line = pending.Text;

                    // // Log every line sent with hex dump for debugging
                    // var bytes = System.Text.Encoding.UTF8.GetBytes(line);
                    // var hex = BitConverter.ToString(bytes).Replace("-", " ");
                    // Controllers.ControllerLog.Log($"GRBL_SEND[{Sent.Count}]: \"{line}\" len={line.Length} hex=[{hex}]");

                    writer.Write(line);
                    writer.Write('\n');
                    writer.Flush();

                    RecordLog("> " + line);

                    RaiseEvent(UpdateStatus, line);
                    RaiseEvent(LineSent, line);

                    Sent.Enqueue(pending);
                }

                // Into Sent like every other line, so their answers settle their own entries
                // and not the lines queued behind them.
                SendLineToGrbl(new PendingLine(CmdViewGCodeState, null));
                SendLineToGrbl(new PendingLine(CmdViewParameters, null));

                while (true)
                {
                    Task<string> lineTask = reader.ReadLineAsync();

                    while (!lineTask.IsCompleted)
                    {
                        if (!Connected)
                        {
                            return;
                        }

                        while (ToSendPriority.TryDequeue(out char priorityChar))
                        {
                            writer.Write(priorityChar);
                            writer.Flush();
                        }

                        if (Mode == OperatingMode.SendFile)
                        {
                            if (File.Count > FilePosition && (File[FilePosition].Length + 1) < (ControllerBufferSize - BufferState))
                            {
                                string sendLine = File[FilePosition];

                                // GRBL has no M6, so a tool change line never reaches it.
                                // Classified through GCodeParser so this and MillingController
                                // cannot disagree about what a tool change line is.
                                bool isM6Line = GCodeParser.IsM6Line(sendLine);

                                if (!isM6Line)
                                {
                                    SendLineToGrbl(new PendingLine(sendLine, null));
                                }
                                else
                                {
                                    RecordLog($"> [M6 intercepted at FilePosition={FilePosition}, not sent to GRBL]");
                                    RecordLog($"> [M6] BufferState={BufferState}, Sent.Count={Sent.Count}, Status={Status}");
                                    RecordLog($"> [M6] WorkPos=({WorkPosition.X:F3}, {WorkPosition.Y:F3}, {WorkPosition.Z:F3})");
                                }

                                // PauseFileOnHold governs whether M0/M1/M2/M30 stop the stream.
                                // M6 pauses whichever way it is set, because carrying on would
                                // cut the rest of the job with the wrong tool.
                                if (PauseLines[FilePosition] && (isM6Line || _settings.PauseFileOnHold))
                                {
                                    RecordLog($"> [PAUSE triggered at FilePosition={FilePosition}, PauseLines[{FilePosition}]=true]");
                                    Mode = OperatingMode.Manual;
                                }

                                if (++FilePosition >= File.Count)
                                {
                                    Mode = OperatingMode.Manual;
                                }

                                filePosChanged = true;
                            }
                        }
                        else if (!LinesHeld
                                 && ToSend.TryPeek(out PendingLine pending)
                                 && (pending.Text.Length + 1) < (ControllerBufferSize - BufferState)
                                 && ToSend.TryDequeue(out PendingLine sendLine))
                        {
                            // A line whose answer is already settled was withdrawn by a caller
                            // that stopped waiting for it.
                            if (sendLine.Waiter?.Task.IsCompleted != true)
                            {
                                SendLineToGrbl(sendLine);
                            }
                        }

                        long nowMs = RunTime.ElapsedMilliseconds;

                        if (nowMs - LastStatusPollMs > StatusPollInterval)
                        {
                            writer.Write(StatusQuery);
                            writer.Flush();
                            LastStatusPollMs = nowMs;
                        }

                        if (filePosChanged && nowMs - LastFilePosUpdateMs > Constants.FilePosUpdateIntervalMs)
                        {
                            RaiseEvent(FilePositionChanged);
                            LastFilePosUpdateMs = nowMs;
                            filePosChanged = false;
                        }

                        Thread.Sleep(WaitTime);
                    }

                    string line = lineTask.Result;

                    if (line == null)
                    {
                        RaiseEvent(Info, "Connection closed by remote end");
                        break;
                    }

                    // A noisy line is dropped, not cleaned: removing the noise could leave an ok
                    // GRBL never sent, and the sender would then overfill GRBL's buffer.
                    if (!CouldBeFromGrbl(line))
                    {
                        Controllers.ControllerLog.Log("Dropped a line GRBL would not send ({0} characters kept): {1}",
                            line.Length,
                            string.Concat(line.Select(c => IsPrintableAscii(c) ? c.ToString() : $"\\u{(int)c:X4}")));
                        RaiseEvent(NonFatalException, Constants.ErrorGarbledLine);
                        continue;
                    }

                    RecordLog("< " + line);

                    if (line == ResponseOk)
                    {
                        AnswerOldest(GrblReply.Ok);
                    }
                    else
                    {
                        if (line.StartsWith(ResponseErrorPrefix))
                        {
                            var refused = TakeOutstanding();

                            if (refused != null)
                            {
                                Controllers.ControllerLog.Log(
                                    "GRBL rejected {0}: {1}", refused.Text, line);

                                RaiseEvent(ReportError, $"{line}: {refused.Text}");

                                var rejection = new GrblRejection(
                                    ParseCode(line, ResponseErrorPrefix),
                                    refused.Text,
                                    GrblCodeTranslator.ExpandError(line));

                                refused.Waiter?.TrySetResult(GrblReply.Refused(rejection));
                            }
                            else
                            {
                                if (RunTime.ElapsedMilliseconds > Constants.ErrorGracePeriodMs)
                                {
                                    RaiseEvent(ReportError, $"Received <{line}> without anything in the Sent Buffer");
                                }
                            }

                            Mode = OperatingMode.Manual;
                        }
                        else if (line.StartsWith("<"))
                        {
                            RaiseEvent(ParseStatus, line);
                        }
                        else if (line.StartsWith(ResponseProbePrefix))
                        {
                            RaiseEvent(ParseProbe, line);
                            RaiseEvent(LineReceived, line);
                        }
                        else if (line.StartsWith("["))
                        {
                            if (line == ResponseAlarmLock)
                            {
                                IsHomed = false;
                            }
                            else if (line == ResponseUnlocked)
                            {
                                // An $X sent before any report read Alarm ends the alarm without
                                // the status ever leaving it.
                                Volatile.Write(ref _alarm, null);
                            }

                            RaiseEvent(UpdateStatus, line);
                            RaiseEvent(LineReceived, line);
                        }
                        else if (line.StartsWith(ResponseAlarmPrefix))
                        {
                            // An alarm ends whatever was running, and the controller reports
                            // only that the machine stopped moving. Without this line the log
                            // does not record which alarm fired.
                            Controllers.ControllerLog.Log("GRBL alarm: {0}", line);
                            // Read before Mode is reset below. GRBL 0.9 names its alarms
                            // instead of numbering them, which leaves no code to keep.
                            int alarmCode = ParseCode(line, ResponseAlarmCodePrefix);
                            Volatile.Write(ref _alarm, alarmCode == NoCode
                                ? null
                                : new GrblAlarm(alarmCode, Mode == OperatingMode.Probe));
                            RaiseEvent(ReportError, line);
                            Mode = OperatingMode.Manual;
                            IsHomed = false;

                            // Whatever GRBL was given is abandoned, not answered: after a failed
                            // homing cycle GRBL still prints ok for the $H, and that ok must not
                            // read as the cycle finishing.
                            Abandon(Sent);

                            // While lines are held, the reset that raised this alarm has
                            // already abandoned everything queued before it. What is queued
                            // now is for GRBL once it is back, such as the $X that clears
                            // this alarm, so it stays queued.
                            if (!LinesHeld)
                            {
                                Abandon(ToSend);
                            }
                        }
                        else if (line.StartsWith(ResponseGrblPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            // The banner means GRBL has restarted, whether coppercli reset it or
                            // not, and dropped every line it held; lines queued while it
                            // restarted are for the GRBL now back, so they are released, not
                            // dropped. A restart coppercli did not cause (the reset button, a
                            // brown-out) may have lost the position homing set.
                            bool coppercliReset = LinesHeld;
                            Abandon(Sent);

                            // GRBL can come back still alarmed, but the alarm that was named is
                            // over: a restart prints no code for the one it is in now.
                            Volatile.Write(ref _alarm, null);
                            Volatile.Write(ref _linesHeldUntilMs, 0);
                            if (!coppercliReset)
                            {
                                IsHomed = false;
                            }

                            RaiseEvent(LineReceived, line);
                            RaiseEvent(ParseStartup, line);
                        }
                        else if (SettingEx.Match(line) is { Success: true } setting)
                        {
                            // The pattern admits only digits, but enough of them overflow a
                            // double to infinity, which no setting can be.
                            if (GrblNumber.TryParse(setting.Groups[2].Value, out double value))
                            {
                                _grblSettings[int.Parse(setting.Groups[1].Value, CultureInfo.InvariantCulture)] = value;
                                RaiseEvent(LineReceived, line);
                            }
                            else
                            {
                                Controllers.ControllerLog.Log("Dropped a setting with no finite value: {0}", line);
                                RaiseEvent(NonFatalException, Constants.ErrorGarbledLine);
                            }
                        }
                        else if (line.Length > 0)
                        {
                            RaiseEvent(LineReceived, line);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                RaiseEvent(ReportError, $"Fatal Error in Work Loop: {ex.Message}");
            }
            finally
            {
                // This runs outside the catch above, on a foreground thread. An escape
                // here would terminate the process while GRBL still holds buffered
                // motion, so nothing is allowed out.
                try
                {
                    if (Connected)
                    {
                        RaiseEvent(() => Disconnect());
                    }
                }
                catch (Exception ex)
                {
                    Controllers.ControllerLog.Log("Disconnect during work-loop teardown failed: {0}", ex.Message);
                }
            }
        }

        public void Connect()
        {
            if (Connected)
            {
                throw new Exception("Already connected. Close the existing connection first.");
            }

            switch (_settings.ConnectionType)
            {
                case ConnectionType.Serial:
                    try
                    {
                        SerialPort port = new SerialPort(_settings.SerialPortName, _settings.SerialPortBaud);
                        port.DtrEnable = _settings.SerialPortDTR;
                        port.Open();
                        Connection = port.BaseStream;
                        Connected = true;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        RaiseEvent(NonFatalException, $"Cannot access {_settings.SerialPortName} - serial port is in use by another connection. Close the existing connection first.");
                    }
                    catch (IOException ex)
                    {
                        RaiseEvent(NonFatalException, $"Cannot open {_settings.SerialPortName}: {ex.Message}");
                    }
                    catch (Exception ex)
                    {
                        RaiseEvent(NonFatalException, $"Serial connection failed: {ex.Message}");
                    }
                    break;
                case ConnectionType.Ethernet:
                    try
                    {
                        RaiseEvent(Info, "Connecting to " + _settings.EthernetIP + ":" + _settings.EthernetPort);
                        ClientEthernet = new TcpClient(_settings.EthernetIP, _settings.EthernetPort);
                        Connected = true;
                        RaiseEvent(Info, "Successful Connection");
                        Connection = ClientEthernet.GetStream();
                    }
                    catch (ArgumentNullException)
                    {
                        RaiseEvent(NonFatalException, "Invalid address or port");
                    }
                    catch (SocketException)
                    {
                        RaiseEvent(NonFatalException, "Connection failure");
                    }
                    break;
                default:
                    throw new Exception("Invalid Connection Type");
            }

            if (!Connected)
            {
                return;
            }

            if (_settings.LogTraffic)
            {
                try
                {
                    Log = new StreamWriter(Constants.SerialTrafficLogPath);
                }
                catch (Exception e)
                {
                    Controllers.ControllerLog.Log("Could not open {0}: {1}", Constants.SerialTrafficLogPath, e.Message);
                    NonFatalException?.Invoke(string.Format(Constants.ErrorTrafficLogNotOpened, Constants.SerialTrafficLogPath));
                }
            }

            ToSendPriority.Clear();
            AbandonOutstanding();
            
            // Carrying a stale IsHomed across a reconnect would let milling skip homing
            // and run every G53 move against a coordinate system that no longer exists.
            IsHomed = false;

            Mode = OperatingMode.Manual;

            PositionUpdateReceived?.Invoke();

            WorkerThread = new Thread(Work);
            WorkerThread.Priority = ThreadPriority.AboveNormal;
            WorkerThread.Start();
        }

        /// <summary>
        /// True while GRBL may still have work queued, so the machine is stopped before the
        /// port closes. Idle alone is not enough: a line just sent sits unparsed in GRBL's
        /// receive buffer while the status still reads Idle.
        /// </summary>
        internal static bool NeedsStopBeforeDisconnect(bool connected, string status, int bytesSent) =>
            connected
            && status != GrblProtocol.StatusDisconnected
            && (status != GrblProtocol.StatusIdle || bytesSent > 0);

        /// <summary>
        /// GRBL keeps working through its planner buffer after the port closes, so it is
        /// stopped first. Written straight to the connection rather than queued, because
        /// Connected is already false and the send queue is no longer drained.
        /// </summary>
        private void SendStop()
        {
            try
            {
                if (Connection != null)
                {
                    WriteStopSequence(Connection);
                }
            }
            catch (Exception ex)
            {
                Controllers.ControllerLog.Log("Stop before disconnect failed: {0}", ex.Message);
            }
        }

        /// <summary>
        /// Feed hold, then soft reset, with GRBL given time to act on each. The hold decelerates
        /// the move to a stop; the reset ends the job and stops the spindle.
        /// </summary>
        internal static void WriteStopSequence(Stream connection)
        {
            connection.WriteByte((byte)GrblProtocol.FeedHold);
            connection.Flush();
            Thread.Sleep(Constants.CommandDelayMs);
            connection.WriteByte((byte)GrblProtocol.SoftReset);
            connection.Flush();
            Thread.Sleep(Constants.ResetWaitMs);
        }

        public void Disconnect()
        {
            // Read before Connected is set false and the worker exits, so Status and BufferState
            // still describe the running machine. Acted on below, once nothing is streaming lines.
            bool stopFirst = NeedsStopBeforeDisconnect(Connected, Status, BufferState);

            if (Log != null)
            {
                Log.Close();
            }
            Log = null;

            Connected = false;

            // Joining from the worker thread itself would deadlock.
            if (WorkerThread != null && WorkerThread != Thread.CurrentThread)
            {
                WorkerThread.Join();
            }

            if (stopFirst)
            {
                SendStop();
            }

            switch (_settings.ConnectionType)
            {
                case ConnectionType.Serial:
                    try
                    {
                        Connection?.Close();
                    }
                    catch
                    {
                    }
                    Connection?.Dispose();
                    Connection = null;
                    break;
                case ConnectionType.Ethernet:
                    try
                    {
                        Connection?.Close();
                        ClientEthernet?.Close();
                    }
                    catch
                    {
                    }
                    Connection = null;
                    ClientEthernet = null;
                    break;
                default:
                    throw new Exception("Invalid Connection Type");
            }

            IsHomed = false;

            // GRBL's alarm is not this connection's to report once it is closed.
            Volatile.Write(ref _alarm, null);

            MachinePosition = new Vector3();
            WorkOffset = new Vector3();
            G54Offset = new Vector3();
            FeedRateRealtime = 0;
            CurrentTLO = 0;

            // The next connection may be to another GRBL.
            _grblSettings.Clear();

            PositionUpdateReceived?.Invoke();

            Status = StatusDisconnected;
            DistanceMode = ParseDistanceMode.Absolute;
            Unit = ParseUnit.Metric;
            Plane = ArcPlane.XY;

            FeedOverride = Constants.OverrideDefaultPercent;
            RapidOverride = Constants.OverrideDefaultPercent;
            SpindleOverride = Constants.OverrideDefaultPercent;

            OverrideChanged?.Invoke();

            PinStateLimitX = false;
            PinStateLimitY = false;
            PinStateLimitZ = false;
            PinStateProbe = false;

            PinStateChanged?.Invoke();

            ToSendPriority.Clear();

            AbandonOutstanding();
        }

        /// <summary>
        /// Clears a Probe mode left behind by the previous operation, which would otherwise
        /// stop the next file from streaming.
        /// </summary>
        public void EnsureManualMode()
        {
            if (Mode == OperatingMode.Probe)
            {
                Mode = OperatingMode.Manual;
            }
        }

        public void SendLine(string line) => QueueLine(line, waiter: null);

        /// <summary>
        /// Queues a line for GRBL once it is fit to send. Both ways of sending come through
        /// here, so what may go on the wire is decided once.
        /// </summary>
        /// <param name="waiter">Completed with GRBL's answer, or null for a caller that does
        /// not wait for one.</param>
        /// <returns>False when nothing was queued, and no answer will ever come.</returns>
        private bool QueueLine(string line, TaskCompletionSource<GrblReply> waiter)
        {
            if (!Connected)
            {
                RaiseEvent(Info, "Not Connected");
                return false;
            }

            if (Mode != OperatingMode.Manual && Mode != OperatingMode.Probe)
            {
                RaiseEvent(Info, "Not in Manual Mode");
                return false;
            }

            // One call must put exactly one line on the wire. An embedded newline or a
            // GRBL real-time byte reaching here would let anything that builds a command
            // from user input append commands of its own.
            if (ContainsControlCharacter(line))
            {
                RaiseEvent(NonFatalException, "Refused a command containing control characters.");
                return false;
            }

            ToSend.Enqueue(new PendingLine(line, waiter));

            // A disconnect that ran between the check above and this enqueue has already
            // abandoned the queue, so this line would wait out its caller's whole timeout.
            if (!Connected)
            {
                waiter?.TrySetResult(GrblReply.Abandoned);
            }

            return true;
        }

        /// <summary>
        /// True if the line holds anything that would break it into more than one
        /// command, or that GRBL would read as a real-time instruction.
        /// </summary>
        public static bool ContainsControlCharacter(string line)
        {
            foreach (char c in line)
            {
                // C0 controls and DEL split the line or are protocol bytes. Tab is
                // legal G-code whitespace, so it is allowed through.
                if ((c < ' ' && c != '\t') || c == (char)0x7F)
                {
                    return true;
                }

                // GRBL's extended real-time commands live at 0x80-0xA0: jog cancel,
                // door, feed and spindle overrides. They act immediately, ahead of
                // anything queued, so they must never ride inside a command.
                if (c >= (char)0x80 && c <= (char)0xA0)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// <see cref="G54Offset"/> is otherwise only as fresh as the last $#, which in the
        /// usual connect-probe-zero-mill sequence predates the operator setting their Z
        /// zero. A caller writing G54 back has to start from a current value, or it moves
        /// the origin instead of restoring it.
        /// </summary>
        /// <returns>False if GRBL did not answer in time; the caller must not rely on
        /// <see cref="G54Offset"/> in that case.</returns>
        public async Task<bool> RefreshWorkOffsetsAsync(int timeoutMs, CancellationToken ct = default)
        {
            // GRBL prints the offsets before its ok for $#, and they are parsed as they
            // arrive, so an ok means G54Offset has been read from this answer.
            return (await SendAsync(CmdViewParameters, timeoutMs, ct).ConfigureAwait(false)).Ran;
        }

        /// <inheritdoc/>
        public async Task<bool> RefreshSettingsAsync(int timeoutMs, CancellationToken ct = default)
        {
            // GRBL lists the settings before its ok for $$, and they are recorded as they
            // arrive, so an ok means TopSpeeds has been read from this answer.
            return (await SendAsync(CmdViewSettings, timeoutMs, ct).ConfigureAwait(false)).Ran;
        }

        public void SoftReset()
        {
            if (!Connected)
            {
                RaiseEvent(Info, "Not Connected");
                return;
            }

            Mode = OperatingMode.Manual;

            // Held first: a line the worker picks up after this cannot reach GRBL before it
            // is back, where the reset would drop it unanswered.
            Volatile.Write(ref _linesHeldUntilMs, Environment.TickCount64 + Constants.ResetAnnounceTimeoutMs);

            ToSendPriority.Clear();

            AbandonOutstanding();

            ToSendPriority.Enqueue(GrblProtocol.SoftReset);

            FeedOverride = Constants.OverrideDefaultPercent;
            RapidOverride = Constants.OverrideDefaultPercent;
            SpindleOverride = Constants.OverrideDefaultPercent;

            OverrideChanged?.Invoke();
        }

        public void SendControl(byte controlchar)
        {
            if (!Connected)
            {
                RaiseEvent(Info, "Not Connected");
                return;
            }

            ToSendPriority.Enqueue((char)controlchar);
        }

        public void FeedHold()
        {
            if (!Connected)
            {
                RaiseEvent(Info, "Not Connected");
                return;
            }

            ToSendPriority.Enqueue(GrblProtocol.FeedHold);
        }

        public void CycleStart()
        {
            if (!Connected)
            {
                RaiseEvent(Info, "Not Connected");
                return;
            }

            ToSendPriority.Enqueue(GrblProtocol.CycleStart);
        }

        public void JogCancel()
        {
            if (!Connected)
            {
                RaiseEvent(Info, "Not Connected");
                return;
            }

            ToSendPriority.Enqueue(GrblProtocol.JogCancel);
        }

        public void FeedOverrideReset()
        {
            if (!Connected)
            {
                return;
            }

            ToSendPriority.Enqueue(GrblProtocol.FeedOverrideReset);
        }

        public void FeedOverrideIncrease()
        {
            if (!Connected)
            {
                return;
            }

            ToSendPriority.Enqueue(GrblProtocol.FeedOverrideIncrease10);
        }

        public void FeedOverrideDecrease()
        {
            if (!Connected)
            {
                return;
            }

            ToSendPriority.Enqueue(GrblProtocol.FeedOverrideDecrease10);
        }

        public void Jog(char axis, double distance, double feed)
        {
            if (!Connected)
            {
                RaiseEvent(Info, "Not Connected");
                return;
            }

            string cmd = string.Format(Constants.DecimalOutputFormat, JogPrefix + "G91F{0:0.#}{1}{2:0.###}", feed, axis, distance);
            SendLine(cmd);
        }

        /// <summary>
        /// Loads <paramref name="file"/> to stream from <paramref name="startAt"/>, a line of it.
        /// Refused while streaming, and for a line outside the file.
        /// </summary>
        /// <returns>Whether the file was loaded.</returns>
        public bool SetFile(IList<string> file, int startAt = 0)
        {
            if (Mode == OperatingMode.SendFile)
            {
                RaiseEvent(Info, "Can't change file while active");
                return false;
            }

            if (startAt != 0 && !IsLineOf(startAt, file.Count))
            {
                RaiseEvent(NonFatalException, Constants.ErrorLineOutsideFile);
                return false;
            }

            bool[] pauselines = new bool[file.Count];

            for (int line = 0; line < file.Count; line++)
            {
                pauselines[line] = GCodeParser.ClassifyPauseLine(file[line]) != PauseMCode.None;
            }

            // Copied, so a caller changing its list afterwards cannot change what streams.
            File = new ReadOnlyCollection<string>(new List<string>(file));
            PauseLines = new ReadOnlyCollection<bool>(pauselines);

            FilePosition = startAt;

            RaiseEvent(FilePositionChanged);
            return true;
        }

        public void ClearFile()
        {
            if (Mode == OperatingMode.SendFile)
            {
                RaiseEvent(Info, "Can't change file while active");
                return;
            }

            File = new ReadOnlyCollection<string>(new string[0]);
            FilePosition = 0;
            RaiseEvent(FilePositionChanged);
        }

        /// <summary>
        /// Begins streaming the loaded file. Returns false if it could not start - not
        /// connected, or not in Manual mode - so the caller can react instead of waiting
        /// for a stream that never began.
        /// </summary>
        public bool FileStart()
        {
            if (!Connected)
            {
                RaiseEvent(Info, "Not Connected");
                return false;
            }

            if (Mode != OperatingMode.Manual)
            {
                RaiseEvent(Info, "Not in Manual Mode");
                return false;
            }

            // // Log machine state and first 20 lines of file for debugging
            // Controllers.ControllerLog.Log($"FILE_START: Mode={Mode}, Status={Status}, FilePosition={FilePosition}, File.Count={File.Count}");
            // Controllers.ControllerLog.Log($"FILE_START: BufferState={BufferState}, ToSend.Count={ToSend.Count}, Sent.Count={Sent.Count}");
            // Controllers.ControllerLog.Log($"FILE_START: WorkPos=({WorkPosition.X:F3}, {WorkPosition.Y:F3}, {WorkPosition.Z:F3})");
            // Controllers.ControllerLog.Log($"FILE_START: MachinePos=({MachinePosition.X:F3}, {MachinePosition.Y:F3}, {MachinePosition.Z:F3})");
            // for (int i = 0; i < Math.Min(20, File.Count); i++)
            // {
            //     var line = File[i];
            //     var bytes = System.Text.Encoding.UTF8.GetBytes(line);
            //     var hex = BitConverter.ToString(bytes).Replace("-", " ");
            //     Controllers.ControllerLog.Log($"FILE[{i}]: \"{line}\" len={line.Length} hex=[{hex}]");
            // }

            Mode = OperatingMode.SendFile;
            return true;
        }

        public void FilePause()
        {
            if (!Connected)
            {
                RaiseEvent(Info, "Not Connected");
                return;
            }

            if (Mode != OperatingMode.SendFile)
            {
                RaiseEvent(Info, "Not in SendFile Mode");
                return;
            }

            Mode = OperatingMode.Manual;
        }

        /// <inheritdoc/>
        public bool ProbeStart()
        {
            if (!Connected)
            {
                RaiseEvent(Info, "Not Connected");
                return false;
            }

            // Compared and set in one step, so two taps of Probe Z cannot both find Manual
            // and both send a probe move.
            if (Interlocked.CompareExchange(
                    ref _mode, (int)OperatingMode.Probe, (int)OperatingMode.Manual)
                != (int)OperatingMode.Manual)
            {
                RaiseEvent(Info, "Can't start probing while running!");
                return false;
            }

            RaiseEvent(OperatingModeChanged);
            return true;
        }

        public void ProbeStop()
        {
            if (!Connected)
            {
                RaiseEvent(Info, "Not Connected");
                return;
            }

            if (Mode != OperatingMode.Probe)
            {
                RaiseEvent(Info, "Not in Probe mode");
                return;
            }

            Mode = OperatingMode.Manual;
        }

        /// <summary>
        /// Whether <paramref name="line"/> is a line of a file of <paramref name="count"/> lines,
        /// where the stream can be put to send it next.
        /// </summary>
        private static bool IsLineOf(int line, int count) => line >= 0 && line < count;

        public void FileGoto(int lineNumber)
        {
            if (Mode == OperatingMode.SendFile)
            {
                return;
            }

            if (!IsLineOf(lineNumber, File.Count))
            {
                RaiseEvent(NonFatalException, Constants.ErrorLineOutsideFile);
                return;
            }

            FilePosition = lineNumber;
            RaiseEvent(FilePositionChanged);
        }

        public void ClearQueue()
        {
            if (Mode != OperatingMode.Manual)
            {
                RaiseEvent(Info, "Not in Manual mode");
                return;
            }

            Abandon(ToSend);
        }

        private void UpdateStatus(string line)
        {
            if (!Connected)
            {
                return;
            }

            if (line.Contains("$J="))
            {
                return;
            }

            if (line.StartsWith(ResponseG54Prefix))
            {
                try
                {
                    G54Offset = Vector3.Parse(TrimToThreeAxes(
                        line.Substring(ResponseG54Prefix.Length).TrimEnd(']')));
                }
                catch
                {
                    RaiseEvent(NonFatalException, "Error while Parsing Status Message");
                }
                return;
            }

            if (line.StartsWith(ResponseTloPrefix))
            {
                try
                {
                    CurrentTLO = GrblNumber.Parse(line.Substring(5, line.Length - 6));
                    RaiseEvent(PositionUpdateReceived);
                }
                catch
                {
                    RaiseEvent(NonFatalException, "Error while Parsing Status Message");
                }
                return;
            }

            try
            {
                MatchCollection mc = GCodeSplitter.Matches(line);
                for (int i = 0; i < mc.Count; i++)
                {
                    Match m = mc[i];

                    if (m.Groups[1].Value != "G")
                    {
                        continue;
                    }

                    double code = GrblNumber.Parse(m.Groups[2].Value);

                    if (code == PlaneXY)
                    {
                        Plane = ArcPlane.XY;
                    }
                    if (code == PlaneYZ)
                    {
                        Plane = ArcPlane.YZ;
                    }
                    if (code == PlaneZX)
                    {
                        Plane = ArcPlane.ZX;
                    }

                    if (code == UnitsInches)
                    {
                        Unit = ParseUnit.Imperial;
                    }
                    if (code == UnitsMillimeters)
                    {
                        Unit = ParseUnit.Metric;
                    }

                    if (code == DistanceAbsolute)
                    {
                        DistanceMode = ParseDistanceMode.Absolute;
                    }
                    if (code == DistanceIncremental)
                    {
                        DistanceMode = ParseDistanceMode.Incremental;
                    }

                    if (code == ToolLengthOffsetCancel)
                    {
                        CurrentTLO = 0;
                    }

                    if (code == ToolLengthOffsetDynamic)
                    {
                        if (mc.Count > (i + 1))
                        {
                            if (mc[i + 1].Groups[1].Value == "Z")
                            {
                                CurrentTLO = GrblNumber.Parse(mc[i + 1].Groups[2].Value);
                                RaiseEvent(PositionUpdateReceived);
                            }
                            i += 1;
                        }
                    }
                }
            }
            catch
            {
                RaiseEvent(NonFatalException, "Error while Parsing Status Message");
            }
        }

        private void ParseStatus(string line)
        {
            MatchCollection statusMatch = StatusEx.Matches(line);

            if (statusMatch.Count == 0)
            {
                ReportBadStatus(line);
                return;
            }

            bool posUpdate = false;
            bool overrideUpdate = false;
            bool pinStateUpdate = false;
            bool resetPins = true;
            Match stateField = null;

            foreach (Match m in statusMatch)
            {
                if (m.Index == 1)
                {
                    stateField = m;
                    continue;
                }

                if (m.Groups[1].Value == FieldOverride)
                {
                    try
                    {
                        string[] parts = m.Groups[2].Value.Split(',');
                        FeedOverride = int.Parse(parts[0]);
                        RapidOverride = int.Parse(parts[1]);
                        SpindleOverride = int.Parse(parts[2]);
                        overrideUpdate = true;
                    }
                    catch { NonFatalException?.Invoke(string.Format("Received Bad Status: '{0}'", line)); }
                }
                else if (m.Groups[1].Value == FieldWorkCoordOffset)
                {
                    try
                    {
                        string OffsetString = m.Groups[2].Value;

                        if (_settings.IgnoreAdditionalAxes)
                        {
                            string[] parts = OffsetString.Split(',');
                            if (parts.Length > 3)
                            {
                                Array.Resize(ref parts, 3);
                                OffsetString = string.Join(",", parts);
                            }
                        }

                        WorkOffset = Vector3.Parse(OffsetString);
                        posUpdate = true;
                    }
                    catch { NonFatalException?.Invoke(string.Format("Received Bad Status: '{0}'", line)); }
                }
                else if (m.Groups[1].Value == FieldPins)
                {
                    resetPins = false;

                    string states = m.Groups[2].Value;

                    bool stateX = states.Contains(PinLimitX);
                    if (stateX != PinStateLimitX)
                    {
                        pinStateUpdate = true;
                    }
                    PinStateLimitX = stateX;

                    bool stateY = states.Contains(PinLimitY);
                    if (stateY != PinStateLimitY)
                    {
                        pinStateUpdate = true;
                    }
                    PinStateLimitY = stateY;

                    bool stateZ = states.Contains(PinLimitZ);
                    if (stateZ != PinStateLimitZ)
                    {
                        pinStateUpdate = true;
                    }
                    PinStateLimitZ = stateZ;

                    bool stateP = states.Contains(PinProbe);
                    if (stateP != PinStateProbe)
                    {
                        pinStateUpdate = true;
                    }
                    PinStateProbe = stateP;
                }
                else if (m.Groups[1].Value == FieldFeed)
                {
                    try
                    {
                        FeedRateRealtime = GrblNumber.Parse(m.Groups[2].Value);
                        posUpdate = true;
                    }
                    catch { NonFatalException?.Invoke(string.Format("Received Bad Status: '{0}'", line)); }
                }
                else if (m.Groups[1].Value == FieldFeedSpindle)
                {
                    try
                    {
                        string[] parts = m.Groups[2].Value.Split(',');
                        FeedRateRealtime = GrblNumber.Parse(parts[0]);
                        SpindleSpeedRealtime = GrblNumber.Parse(parts[1]);
                        posUpdate = true;
                    }
                    catch { NonFatalException?.Invoke(string.Format("Received Bad Status: '{0}'", line)); }
                }
            }

            if (resetPins)
            {
                pinStateUpdate = PinStateLimitX | PinStateLimitY | PinStateLimitZ | PinStateProbe;

                PinStateLimitX = false;
                PinStateLimitY = false;
                PinStateLimitZ = false;
                PinStateProbe = false;
            }

            Vector3 NewMachinePosition = MachinePosition;

            foreach (Match m in statusMatch)
            {
                if (m.Groups[1].Value == FieldMachinePos || m.Groups[1].Value == FieldWorkPos)
                {
                    try
                    {
                        string PositionString = TrimToThreeAxes(m.Groups[2].Value);

                        NewMachinePosition = Vector3.Parse(PositionString);

                        if (m.Groups[1].Value == FieldWorkPos)
                        {
                            NewMachinePosition += WorkOffset;
                        }

                        if (NewMachinePosition != MachinePosition)
                        {
                            posUpdate = true;
                            MachinePosition = NewMachinePosition;
                        }
                    }
                    catch { NonFatalException?.Invoke(string.Format("Received Bad Status: '{0}'", line)); }
                }
            }

            // The state word and the count go last: a run that sees Idle at its target, or a
            // new report counted, then reads this report's pins and position, not the last one's.
            if (stateField != null)
            {
                SetStatus(stateField.Groups[1].Value, stateField.Groups[2].Value);
            }

            Interlocked.Increment(ref _statusReportCount);

            if (posUpdate && Connected)
            {
                PositionUpdateReceived?.Invoke();
            }

            if (overrideUpdate && Connected)
            {
                OverrideChanged?.Invoke();
            }

            if (pinStateUpdate && Connected)
            {
                PinStateChanged?.Invoke();
            }

            if (Connected)
            {
                StatusReceived?.Invoke(line);
            }

            // Door is never cleared here. GRBL reports Door when the safety interlock
            // opens, and a CycleStart there restarts the spindle and resumes motion while
            // the operator may be reaching into the enclosure.
            if (Mode == OperatingMode.Manual && EnableAutoStateClear)
            {
                long now = Environment.TickCount64;
                if (now - _lastStateClearAttemptMs > StateClearIntervalMs)
                {
                    if (Status.StartsWith(StatusAlarm))
                    {
                        _lastStateClearAttemptMs = now;
                        SendLine(CmdUnlock);
                    }
                }
            }
        }

        private void ParseProbe(string line)
        {
            var probeFinished = ProbeFinished;

            if (probeFinished == null)
            {
                return;
            }

            Match probeMatch = ProbeEx.Match(line);

            Group pos = probeMatch.Groups["Pos"];
            Group success = probeMatch.Groups["Success"];

            if (!probeMatch.Success || !(pos.Success & success.Success))
            {
                NonFatalException?.Invoke(string.Format(Constants.ErrorBadProbeLine, line));
                return;
            }

            Vector3 ProbePos;
            try
            {
                ProbePos = Vector3.Parse(TrimToThreeAxes(pos.Value));
            }
            catch (Exception)
            {
                // Rethrowing would end the thread that reads the machine. The probe's wait times
                // out instead and reports the timeout.
                NonFatalException?.Invoke(string.Format(Constants.ErrorBadProbeLine, line));
                return;
            }

            LastProbePosMachine = ProbePos;

            ProbePos -= WorkOffset;
            ProbePos.X += _settings.ProbeOffsetX;
            ProbePos.Y += _settings.ProbeOffsetY;

            bool ProbeSuccess = success.Value == "1";

            probeFinished.Invoke(ProbePos, ProbeSuccess);
        }

        private void ParseStartup(string line)
        {
            Match m = StartupRegex.Match(line);

            int major, minor;
            char rev;

            if (!m.Success ||
                !int.TryParse(m.Groups[1].Value, out major) ||
                !int.TryParse(m.Groups[2].Value, out minor) ||
                !char.TryParse(m.Groups[3].Value, out rev))
            {
                RaiseEvent(Info, "Could not parse startup message.");
                return;
            }

            Version v = new Version(major, minor, (int)rev);
            if (v < Constants.MinimumGrblVersion)
            {
                ReportError("Outdated version of grbl detected!");
                ReportError($"Please upgrade to at least grbl v{Constants.MinimumGrblVersion.Major}.{Constants.MinimumGrblVersion.Minor}{(char)Constants.MinimumGrblVersion.Build}");
            }
        }

        /// <summary>
        /// GRBL sends only printable ASCII, so a line holding anything else is line noise or comes
        /// from a device that is not GRBL. Checked here, once, it keeps terminal escapes off every
        /// screen and other scripts' digits out of every number parsed below.
        /// </summary>
        /// <summary>
        /// GRBL sends only printable ASCII, and no line longer than
        /// <see cref="Constants.MaxReceivedLineLength"/>.
        /// </summary>
        private static bool CouldBeFromGrbl(string line) =>
            line.Length <= Constants.MaxReceivedLineLength && line.All(IsPrintableAscii);

        private static bool IsPrintableAscii(char c) => c >= FirstPrintableAscii && c <= LastPrintableAscii;

        private const char FirstPrintableAscii = ' ';
        private const char LastPrintableAscii = '~';

        /// <summary>What <see cref="ParseCode"/> returns for a line with no number.</summary>
        private const int NoCode = -1;

        /// <summary>The number in "error:N" or "ALARM:N", or <see cref="NoCode"/>.</summary>
        private static int ParseCode(string line, string prefix)
        {
            if (!line.StartsWith(prefix))
            {
                return NoCode;
            }

            return int.TryParse(line.Substring(prefix.Length).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int code)
                ? code
                : NoCode;
        }

        private void ReportError(string error)
        {
            NonFatalException?.Invoke(GrblCodeTranslator.ExpandError(error));
        }

        private void ReportBadStatus(string line)
        {
            NonFatalException?.Invoke($"Received Bad Status: '{line}'");
        }

        private string TrimToThreeAxes(string positionString)
        {
            if (_settings.IgnoreAdditionalAxes)
            {
                string[] parts = positionString.Split(',');
                if (parts.Length > 3)
                {
                    Array.Resize(ref parts, 3);
                    return string.Join(",", parts);
                }
            }
            return positionString;
        }

        private void RaiseEvent(Action<string> action, string param)
        {
            action?.Invoke(param);
        }

        private void RaiseEvent(Action action)
        {
            action?.Invoke();
        }
    }
}
