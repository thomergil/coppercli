#nullable enable
using System;
using System.Globalization;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using coppercli.Core.Communication;
using coppercli.Core.Util;
using static coppercli.Core.Communication.Machine;

namespace coppercli.Tests.Fakes
{
    /// <summary>
    /// An IMachine whose state a test sets directly. Nothing moves or changes on its own here
    /// apart from the door rules and the moves in <see cref="ApplyMove"/>; a test that needs
    /// a move to take time uses FakeMachine instead.
    /// </summary>
    public class MockMachine : IMachine, IDisposable
    {
        public OperatingMode Mode { get; set; } = OperatingMode.Manual;
        /// <inheritdoc/>
        public string StatusSubState { get; set; } = string.Empty;

        /// <summary>Leaving Alarm forgets the alarm, as Machine does.</summary>
        public string Status
        {
            get => _status;
            set
            {
                // Tests also write the substate into the word, as "Alarm:1".
                if (_status.StartsWith(GrblProtocol.StatusAlarm, StringComparison.Ordinal)
                    && !value.StartsWith(GrblProtocol.StatusAlarm, StringComparison.Ordinal))
                {
                    Alarm = null;
                }
                _status = value;
            }
        }

        private string _status = GrblProtocol.StatusIdle;

        public MockMachine()
        {
            AnswerTo = line => DoorModel.Answer(line, Status);

            _door = new DoorModel(
                SetStatus,
                () => Mode == OperatingMode.SendFile
                    ? GrblProtocol.StatusRun
                    : GrblProtocol.StatusIdle);
        }
        public Vector3 WorkPosition { get; set; } = new Vector3();
        public Vector3 MachinePosition { get; set; } = new Vector3();
        public Vector3 WorkOffset { get; set; } = new Vector3();
        public Vector3 G54Offset { get; set; } = new Vector3();

        /// <summary>Set false for a machine that does not reply to $#.</summary>
        public bool WorkOffsetQuerySucceeds { get; set; } = true;
        public int WorkOffsetQueryCount { get; private set; }

        public Task<bool> RefreshWorkOffsetsAsync(int timeoutMs, CancellationToken ct = default)
        {
            WorkOffsetQueryCount++;
            return Task.FromResult(WorkOffsetQuerySucceeds);
        }
        public bool Connected { get; set; } = true;
        public bool IsHomed
        {
            get => _isHomed;
            set
            {
                _isHomed = value;
                StoppedWhileCutting = false;
            }
        }

        private bool _isHomed;

        public bool StoppedWhileCutting { get; private set; }

        public void NoteStoppedWhileCutting() => StoppedWhileCutting = IsHomed;
        private int _homingCycles;
        public bool IsHoming => Volatile.Read(ref _homingCycles) > 0;
        public void BeginHoming() => Interlocked.Increment(ref _homingCycles);
        public void EndHoming() => Interlocked.Decrement(ref _homingCycles);

        /// <summary>GRBL answering the status poll, so a wait for a fresh reading ends the
        /// way it does on the machine. Set Answering false for a GRBL that has gone quiet.</summary>
        public StatusPoll Poll { get; } = new StatusPoll();

        public long StatusReportCount => Poll.Count;

        /// <summary>The same instance until LoadFile replaces it, as Machine.File is.</summary>
        public ReadOnlyCollection<string> File { get; private set; } = new List<string>().AsReadOnly();

        public int FeedOverride { get; set; } = Constants.OverrideDefaultPercent;
        public int RapidOverride { get; set; } = Constants.OverrideDefaultPercent;

        /// <summary>What a test says GRBL's top speeds are; null until it says.</summary>
        public Vector3? TopSpeeds { get; set; }

        /// <summary>How many times a run has asked GRBL for its settings.</summary>
        public int SettingsRefreshCount { get; private set; }

        /// <summary>False to have GRBL not list its settings.</summary>
        public bool SettingsRefreshSucceeds { get; set; } = true;

        public Task<bool> RefreshSettingsAsync(int timeoutMs, CancellationToken ct = default)
        {
            SettingsRefreshCount++;
            return Task.FromResult(SettingsRefreshSucceeds);
        }
        public int FilePosition { get; set; }

        public List<string> SentCommands { get; } = new();

        // GRBL's door rules, shared with the other two doubles.
        private readonly DoorModel _door;
        public int FeedHoldCount { get; private set; }
        public int CycleStartCount { get; private set; }
        public int SoftResetCount { get; private set; }
        public int ProbeStartCount { get; private set; }
        public int ProbeStopCount { get; private set; }

        public Vector3 LastProbePosMachine { get; set; } = new Vector3();

        /// <inheritdoc/>
        public bool PinStateProbe { get; set; }

        /// <inheritdoc/>
        public GrblAlarm? Alarm { get; set; }

        /// <summary>
        /// Raised for every line sent, so a test can change the mock's state in response to a
        /// command.
        /// </summary>
        public event Action<string>? LineSent;

        /// <inheritdoc/>
        public async Task<GrblReply> SendAsync(string line, int timeoutMs, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();

            GrblReply reply = Receive(line);
            if (reply.Answer == GrblAnswer.NoAnswer)
            {
                // The line was received and nothing comes back, so the caller waits out its
                // own timeout, as it would on a machine that received it and went quiet.
                await Task.Delay(timeoutMs, ct).ConfigureAwait(false);
            }

            return reply;
        }

        public void SendLine(string line) => Receive(line);

        /// <summary>
        /// Takes a line as GRBL would: records it, and acts on it only if GRBL would run it.
        /// Both ways of sending come through here.
        /// </summary>
        private GrblReply Receive(string line)
        {
            SentCommands.Add(line);

            GrblReply reply = AnswerTo(line);
            if (reply.Ran)
            {
                // $X clears the alarm the soft reset below raises on a busy machine.
                if (DoorModel.ClearsAlarm(line, Status))
                {
                    SetStatus(GrblProtocol.StatusIdle, string.Empty);
                }

                ApplyMove(line);
            }

            LineSent?.Invoke(line);
            return reply;
        }

        /// <summary>
        /// What GRBL answers the lines it is sent: by default, <see cref="DoorModel.Answer"/>
        /// for this double's state. A test about the answer sets its own.
        /// </summary>
        public Func<string, GrblReply> AnswerTo { get; set; }

        /// <summary>Set true for a machine that accepts a move and never reaches the target.</summary>
        public bool IgnoreMoves { get; set; }

        /// <summary>
        /// Follows a G0 or G1, on the axes it names and in the frame it names (G53 moves the
        /// machine position, anything else the work position), so a caller waiting for a move
        /// to arrive sees it arrive. A move sent while the machine holds is recorded and not
        /// applied, and nothing applies it when the hold lifts: a test that needs it to land
        /// sets the position itself.
        /// </summary>
        private void ApplyMove(string line)
        {
            if (IgnoreMoves || DoorModel.Holding(Status))
            {
                return;
            }

            var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            bool machineFrame = words.Length > 0 && words[0] == GrblProtocol.CmdMachineCoords;
            int motion = machineFrame ? 1 : 0;
            if (words.Length <= motion
                || (words[motion] != GrblProtocol.CmdRapidMove && words[motion] != GrblProtocol.CmdLinearMove))
            {
                return;
            }

            var from = machineFrame ? MachinePosition : WorkPosition;
            var to = new Vector3(
                GCodeWords.Axis(line, 'X') ?? from.X,
                GCodeWords.Axis(line, 'Y') ?? from.Y,
                GCodeWords.Axis(line, 'Z') ?? from.Z);

            if (machineFrame)
            {
                MachinePosition = to;
            }
            else
            {
                WorkPosition = to;
            }
        }

        public bool RefuseFileStart { get; set; }

        public bool FileStart()
        {
            if (RefuseFileStart || Mode != OperatingMode.Manual)
            {
                return false;
            }

            Mode = OperatingMode.SendFile;
            OperatingModeChanged?.Invoke();
            return true;
        }

        public void EnsureManualMode()
        {
            if (Mode == OperatingMode.Probe)
            {
                Mode = OperatingMode.Manual;
            }
        }

        public void FileGoto(int line)
        {
            FilePosition = line;
            FilePositionChanged?.Invoke();
        }

        /// <inheritdoc cref="DoorModel.RestoreMs"/>
        public int DoorRestoreMs
        {
            get => _door.RestoreMs;
            set => _door.RestoreMs = value;
        }

        /// <inheritdoc cref="DoorModel.IgnoreCycleStart"/>
        public bool IgnoreCycleStart
        {
            get => _door.IgnoreCycleStart;
            set => _door.IgnoreCycleStart = value;
        }

        public void Dispose() => _door.Dispose();

        public void FeedHold()
        {
            FeedHoldCount++;
            // Moves here finish at once, so the hold has nothing to slow down.
            if (DoorModel.FeedHoldApplies(Status))
            {
                SetStatus(GrblProtocol.StatusHold, GrblProtocol.HoldSubStateComplete);
            }
        }

        public void CycleStart()
        {
            CycleStartCount++;

            if (Status.StartsWith(GrblProtocol.StatusHold))
            {
                SetStatus(GrblProtocol.StatusRun, string.Empty);
                return;
            }

            _door.CycleStart(Status, StatusSubState);
        }

        public static MockMachine AtADoor(string subState)
        {
            var machine = new MockMachine();
            machine.SetStatus(GrblProtocol.StatusDoor, subState);
            return machine;
        }

        public void SimulateDoorOpen() =>
            SetStatus(GrblProtocol.StatusDoor, GrblProtocol.DoorSubStateAjar);

        /// <summary>
        /// The enclosure reads closed and GRBL keeps holding until it takes a cycle start.
        /// </summary>
        public void SimulateDoorClosedAndHolding() =>
            SetStatus(GrblProtocol.StatusDoor, GrblProtocol.DoorSubStateClosed);

        /// <summary>GRBL is moving the parked axes back after a cycle start.</summary>
        public void SimulateDoorResuming() =>
            SetStatus(GrblProtocol.StatusDoor, GrblProtocol.DoorSubStateResuming);

        /// <summary>
        /// Writes state and substate together, the way Machine does. Set separately, a Hold
        /// could carry a leftover door substate, which GRBL never produces.
        /// </summary>
        private void SetStatus(string state, string subState)
        {
            Status = state;
            StatusSubState = subState;
            StatusChanged?.Invoke();
        }

        public void SoftReset()
        {
            SoftResetCount++;
            Mode = OperatingMode.Manual;
            bool alarms = DoorModel.ResetAlarms(Status, StatusSubState);

            // Machine clears IsHomed on the ALARM line, or on the unlock message GRBL prints
            // after a reset that leaves it alarmed.
            if (alarms)
            {
                IsHomed = false;
            }

            SetStatus(alarms ? GrblProtocol.StatusAlarm + ":1" : GrblProtocol.StatusIdle, string.Empty);

            // GRBL's banner after the reset ends the alarm that was named.
            Alarm = null;
            OperatingModeChanged?.Invoke();
        }

        public bool ProbeStartSucceeds { get; set; } = true;

        /// <summary>As Machine does: an open cycle is Probe mode, which a reset or alarm ends.</summary>
        public bool ProbeStart()
        {
            ProbeStartCount++;
            if (ProbeStartSucceeds)
            {
                Mode = OperatingMode.Probe;
            }
            return ProbeStartSucceeds;
        }

        public void ProbeStop()
        {
            ProbeStopCount++;
            if (Mode == OperatingMode.Probe)
            {
                Mode = OperatingMode.Manual;
            }
        }

#pragma warning disable CS0067 // Event is never used (required by interface)
        public event Action<string>? StatusReceived;
        public event Action<Vector3, bool>? ProbeFinished;
        public event Action<string>? NonFatalException;
        public event Action<string>? Info;
        public event Action? ConnectionStateChanged;
        public event Action? StatusChanged;
        public event Action? OperatingModeChanged;
        public event Action? FilePositionChanged;
#pragma warning restore CS0067

        public void LoadFile(params string[] lines)
        {
            File = new List<string>(lines).AsReadOnly();
            FilePosition = 0;
        }

        /// <summary>
        /// Takes a status as GRBL writes it on the wire, e.g. "Door:1", and splits it the way
        /// Machine does.
        /// </summary>
        public void SimulateStatusChange(string newStatus)
        {
            int colon = newStatus.IndexOf(':');
            SetStatus(
                colon < 0 ? newStatus : newStatus.Substring(0, colon),
                colon < 0 ? string.Empty : newStatus.Substring(colon + 1));
            StatusReceived?.Invoke($"<{newStatus}|MPos:0,0,0|WPos:0,0,0>");
        }

        public void SimulateModeChange(OperatingMode newMode)
        {
            Mode = newMode;
            OperatingModeChanged?.Invoke();
        }

        public void SimulateProbeFinished(Vector3 position, bool success)
        {
            ProbeFinished?.Invoke(position, success);
        }


        public void SimulateError(string message)
        {
            NonFatalException?.Invoke(message);
        }

        public void SimulateFileProgress(int newPosition)
        {
            FilePosition = newPosition;
            FilePositionChanged?.Invoke();
        }

        public void ResetRecording()
        {
            SentCommands.Clear();
            FeedHoldCount = 0;
            CycleStartCount = 0;
            SoftResetCount = 0;
            ProbeStartCount = 0;
            ProbeStopCount = 0;
        }

        public bool WasCommandSent(string command) => SentCommands.Contains(command);

        /// <summary>Matches each line sent against a .NET regular expression.</summary>
        public bool WasCommandSentMatching(string pattern)
        {
            foreach (var cmd in SentCommands)
            {
                if (System.Text.RegularExpressions.Regex.IsMatch(cmd, pattern))
                {
                    return true;
                }
            }
            return false;
        }
    }
}
