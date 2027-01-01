using System;
using System.Linq;
using System.Threading.Tasks;
using coppercli.Core.Controllers;
using System.Threading;
using coppercli.Core.Communication;
using coppercli.Core.Settings;
using coppercli.Core.Util;
using coppercli.Tests.Fakes;
using Xunit;

namespace coppercli.Tests
{
    /// <summary>
    /// FakeGrbl is driven here through the real Machine over a loopback socket. Where the
    /// simulator diverges from GRBL, every test built on it passes on behavior the machine
    /// does not have.
    /// </summary>
    public class FakeGrblTests
    {
        private const string Loopback = "127.0.0.1";

        /// <summary>Long enough to span several status polls, so the quiet is observable.</summary>
        private const int HomingCycleMs = 500;

        /// <summary>Bounds a homing wait in a test, well below HomingTimeoutMs.</summary>
        private const int HomingWaitMs = 5000;

        /// <summary>
        /// How long the simulated GRBL takes to restart: long enough that a line sent without
        /// waiting for its banner arrives mid-restart and is lost.
        /// </summary>
        private const int RebootQuietMs = 900;

        /// <summary>Bounds the retract in a test, well below ZHeightWaitTimeoutMs.</summary>
        private const int RetractWaitMs = 3000;

        /// <summary>A line GRBL accepts and does nothing with: a dwell of no time.</summary>
        private const string HarmlessLine = "G4 P0";

        /// <summary>Short enough to expire while GRBL is still restarting.</summary>
        private const int ShortAnswerWaitMs = 100;

        /// <summary>The alarm GRBL raises when homing cannot find a limit switch.</summary>
        private const int AlarmHomingNoSwitch = 9;

        [Fact]
        public void TheRealMachine_ConnectsAndReadsStatus()
        {
            using var grbl = new FakeGrbl();
            var settings = new MachineSettings
            {
                ConnectionType = ConnectionType.Ethernet,
                EthernetIP = Loopback,
                EthernetPort = grbl.Port
            };

            var machine = new Machine(settings);
            try
            {
                machine.Connect();
                Assert.True(machine.Connected);

                // Status arrives on the worker thread, so Connect returns before the first
                // report.
                WebServerFixture.WaitUntil(
                    () => machine.Status == GrblProtocol.StatusIdle,
                    "the simulated machine to report Idle");

                machine.SendLine(DoorTestMove.Line());
                DoorTestMove.WaitUntilItLands(machine);

                Assert.Equal(DoorTestMove.TargetZ, machine.MachinePosition.Z, DoorTestMove.PositionDecimals);
            }
            finally
            {
                machine.Disconnect();
            }
        }

        /// <summary>
        /// GRBL executes nothing while it holds at the door: lines arrive, queue, and run on
        /// the cycle start. A double that moved anyway would pass a retract queued at the
        /// door, which on the real machine runs only once the hold lifts.
        /// </summary>
        [Fact]
        public void AMoveSentWhileHoldingAtTheDoor_SitsInThePlanner()
        {
            using var grbl = new FakeGrbl();
            var machine = grbl.ConnectedMachine();
            try
            {
                grbl.SimulateDoorClosedAndHolding();
                WebServerFixture.WaitUntil(() => MachineWait.IsDoor(machine), "the door hold");

                machine.SendLine(DoorTestMove.Line());
                Thread.Sleep(DoorTestMove.SettleMs);

                Assert.Equal(0.0, machine.MachinePosition.Z, DoorTestMove.PositionDecimals);

                machine.CycleStart();
                DoorTestMove.WaitUntilItLands(machine);
            }
            finally
            {
                machine.Disconnect();
            }
        }

        /// <summary>
        /// GRBL alarms on a soft reset out of a door hold, and $X clears it. StopAndResetAsync
        /// sends that unlock; a double that never alarms would not show whether it does.
        /// </summary>
        [Fact]
        public async Task ASoftResetOutOfADoorHold_AlarmsAndIsClearedByUnlock()
        {
            using var grbl = new FakeGrbl();
            var machine = grbl.ConnectedMachine();
            try
            {
                grbl.SimulateDoorClosedAndHolding();
                WebServerFixture.WaitUntil(() => MachineWait.IsDoor(machine), "the door hold");

                Assert.True(
                    await MachineWait.StopAndResetAsync(machine), "the stop did not see the door");

                WebServerFixture.WaitUntil(
                    () => MachineWait.IsIdle(machine), "the unlock to clear the alarm the reset raised");
                Assert.Contains(GrblProtocol.CmdUnlock, grbl.Received);
            }
            finally
            {
                machine.Disconnect();
            }
        }

        /// <summary>
        /// GRBL runs the homing cycle from a loop that services no status query, so it goes
        /// quiet for the whole cycle. The status poll runs on its own schedule, so the answer
        /// to a '?' issued just before the $H lands just after it. Counting that one report
        /// as GRBL still answering reads a machine that is homing as one that refused the
        /// command - and the caller then soft-resets a live homing cycle.
        /// </summary>
        [Fact]
        public async Task AHomingCycle_IsNotReadAsARefusal_WhenOneReportWasStillInFlight()
        {
            using var grbl = new FakeGrbl { HomingMs = HomingCycleMs };
            var machine = grbl.ConnectedMachine();
            try
            {
                var outcome = await MachineWait.HomeAsync(machine, HomingWaitMs);

                Assert.True(outcome.Success,
                    "a homing cycle that ran to completion was reported as refused: "
                    + (outcome.Reason ?? "no reason given"));
                Assert.True(machine.IsHomed);
            }
            finally
            {
                machine.Disconnect();
            }
        }

        /// <summary>
        /// A stop during homing resets GRBL, and GRBL fails the cycle with an alarm when it
        /// does. It then refuses every G-code line until the lock is cleared, so a stop that
        /// does not clear it leaves the spindle command and the safety retract rejected and
        /// the tool wherever the cycle left it.
        /// </summary>
        [Fact]
        public async Task AStopDuringHoming_ClearsTheAlarmItRaised_SoTheRetractIsAccepted()
        {
            using var grbl = new FakeGrbl { HomingMs = int.MaxValue, RebootMs = RebootQuietMs };
            var machine = grbl.ConnectedMachine();
            try
            {
                machine.SendLine(GrblProtocol.CmdHome);
                WebServerFixture.WaitUntil(
                    () => grbl.Received.Contains(GrblProtocol.CmdHome),
                    "the simulated machine to take the homing command");

                await MachineWait.StopAndResetAsync(machine);

                Assert.Contains(GrblProtocol.CmdUnlock, grbl.Received);
                Assert.False(MachineWait.IsAlarm(machine),
                    "the stop left GRBL alarmed, so every line it sends next is refused");

                Assert.True(
                    await MachineWait.SafetyRetractZAsync(machine, Constants.SafeClearanceZ, RetractWaitMs),
                    "the safety retract was refused by a machine the stop left locked out");
            }
            finally
            {
                machine.Disconnect();
            }
        }

        /// <summary>
        /// GRBL 1.1 still prints ok for a $H whose cycle failed, after the alarm. Read as the
        /// $H's answer, that ok homes a machine that never found its switches, and every
        /// later G53 move goes to an origin it does not have.
        /// </summary>
        [Fact]
        public async Task AFailedHomingCycle_IsNotReadAsHomed()
        {
            using var grbl = new FakeGrbl { HomingMs = int.MaxValue };
            var machine = grbl.ConnectedMachine();
            try
            {
                var homing = MachineWait.HomeAsync(machine, HomingWaitMs);
                WebServerFixture.WaitUntil(
                    () => grbl.Received.Contains(GrblProtocol.CmdHome), "the homing command");

                grbl.SimulateHomingFailure(AlarmHomingNoSwitch);
                var outcome = await homing;

                Assert.False(outcome.Success, "a failed homing cycle was read as homed");
                Assert.False(machine.IsHomed);
            }
            finally
            {
                machine.Disconnect();
            }
        }

        /// <summary>
        /// GRBL restarting on its own drops what it held and can lose the position homing set.
        /// Its banner is the only sign, so a caller waiting on a line it dropped must hear
        /// that, and the machine must stop reading as homed.
        /// </summary>
        [Fact]
        public async Task ARestartGrblAnnounces_AbandonsWhatWasOutstanding_AndClearsHomed()
        {
            using var grbl = new FakeGrbl { HomingMs = int.MaxValue };
            var machine = grbl.ConnectedMachine();
            try
            {
                machine.IsHomed = true;
                var pending = machine.SendAsync(GrblProtocol.CmdHome, HomingWaitMs);
                WebServerFixture.WaitUntil(
                    () => grbl.Received.Contains(GrblProtocol.CmdHome), "the homing command");

                grbl.SimulateRestart();

                Assert.Equal(GrblAnswer.Abandoned, (await pending).Answer);
                Assert.False(machine.IsHomed);
            }
            finally
            {
                machine.Disconnect();
            }
        }

        /// <summary>
        /// A caller that stops waiting has been told the line got no answer, and acts on that.
        /// A line still waiting to go out must then not go out later behind their back.
        /// </summary>
        [Fact]
        public async Task ALineThatTimesOutBeforeItIsSent_IsNeverSent()
        {
            using var grbl = new FakeGrbl { RebootMs = RebootQuietMs };
            var machine = grbl.ConnectedMachine();
            try
            {
                // Lines wait for GRBL's banner after a reset, so this one is still queued
                // when its wait runs out.
                machine.SoftReset();
                var reply = await machine.SendAsync(HarmlessLine, ShortAnswerWaitMs);
                Assert.Equal(GrblAnswer.NoAnswer, reply.Answer);

                // Anything sent after the restart reaches GRBL, so once this has, the
                // withdrawn line would have too.
                Assert.True((await machine.SendAsync(GrblProtocol.CmdUnlock, HomingWaitMs)).Ran);
                Assert.DoesNotContain(HarmlessLine, grbl.Received);
            }
            finally
            {
                machine.Disconnect();
            }
        }

        private const string BannerPrefix = "Grbl";

        /// <summary>
        /// The machine reports ALARM:3 by the text of grbl_alarm_codes_en_US.csv, not the code.
        /// </summary>
        private const string AbortAlarmText = "Reset while in motion";

        private static bool IsAbortAlarm(string line) =>
            line.Contains(AbortAlarmText, StringComparison.Ordinal);

        private static System.Collections.Concurrent.ConcurrentQueue<string> RecordLines(Machine machine)
        {
            var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
            machine.LineReceived += lines.Enqueue;

            // The machine reports an alarm through its error event, not as a received line.
            machine.NonFatalException += lines.Enqueue;
            return lines;
        }

        /// <summary>
        /// GRBL keeps its alarm through a soft reset: with no motion to abort it prints no
        /// ALARM:3, only its banner and then the request to be unlocked. A double that came back
        /// Idle, or aborted a cycle that was not running, would make every stop test pass on
        /// behavior the machine does not have.
        /// </summary>
        [Fact]
        public void ASoftResetFromAlarm_ComesBackAlarmed_WithTheBannerAndTheLockMessage_AndNoAbort()
        {
            using var grbl = new FakeGrbl();
            var machine = grbl.ConnectedMachine();
            try
            {
                var lines = RecordLines(machine);
                grbl.SimulateHardLimit();
                WebServerFixture.WaitUntil(() => MachineWait.IsAlarm(machine), "the alarm");

                machine.SoftReset();

                WebServerFixture.WaitUntil(
                    () => lines.Contains(GrblProtocol.ResponseAlarmLock), "the unlock message after the banner");
                var seen = lines.ToArray();
                Assert.True(
                    Array.FindIndex(seen, l => l.StartsWith(BannerPrefix, StringComparison.Ordinal))
                    < Array.IndexOf(seen, GrblProtocol.ResponseAlarmLock),
                    "the banner did not come before the unlock message: " + string.Join(" | ", seen));
                Assert.DoesNotContain(seen, IsAbortAlarm);
                WebServerFixture.WaitUntil(
                    () => MachineWait.IsAlarm(machine), "the status to read Alarm: the reset cleared an alarm GRBL keeps");
            }
            finally
            {
                machine.Disconnect();
            }
        }

        /// <summary>
        /// A reset while the axes move aborts the cycle: GRBL prints ALARM:3 before its banner,
        /// and comes back alarmed.
        /// </summary>
        [Fact]
        public void ASoftResetWhileMoving_PrintsTheAbortAlarm_BeforeTheBanner()
        {
            using var grbl = new FakeGrbl();
            var machine = grbl.ConnectedMachine();
            try
            {
                var lines = RecordLines(machine);
                grbl.SimulateMoving();
                WebServerFixture.WaitUntil(
                    () => machine.Status.StartsWith(GrblProtocol.StatusRun, StringComparison.Ordinal), "the move");

                machine.SoftReset();

                WebServerFixture.WaitUntil(
                    () => lines.Contains(GrblProtocol.ResponseAlarmLock), "the unlock message after the banner");
                var seen = lines.ToArray();
                int abort = Array.FindIndex(seen, IsAbortAlarm);
                Assert.True(abort >= 0, "no ALARM:3 for a reset during a move: " + string.Join(" | ", seen));
                Assert.True(
                    abort < Array.FindIndex(seen, l => l.StartsWith(BannerPrefix, StringComparison.Ordinal)),
                    "ALARM:3 came after the banner: " + string.Join(" | ", seen));
                WebServerFixture.WaitUntil(() => MachineWait.IsAlarm(machine), "the status to read Alarm after the reset");
            }
            finally
            {
                machine.Disconnect();
            }
        }

        /// <summary>
        /// GRBL tests the probe input before a probe moves and alarms with ALARM:4 when it is
        /// already triggered. The machine reads the input from Pn:P, keeps the alarm's code
        /// while it lasts, and the operator is told the probe was touching something.
        /// </summary>
        [Fact]
        public async Task AProbeFromATriggeredInput_AlarmsAndIsNamed_UntilTheUnlock()
        {
            using var grbl = new FakeGrbl { ProbeInputTriggered = true };
            var machine = grbl.ConnectedMachine();
            try
            {
                WebServerFixture.WaitUntil(() => machine.PinStateProbe, "the status to show the probe input");

                MachineWait.OpenProbeCycle(machine);
                machine.SendLine($"{GrblProtocol.CmdProbeToward} Z-5.000 F100.0");
                // GRBL answers the probe line ok after its ALARM:4. A $X sent before that ok
                // arrives would take it as its own answer, so the unlock waits for the report
                // that reads Alarm, which comes after the ok.
                WebServerFixture.WaitUntil(
                    () => machine.Alarm != null && machine.Status == GrblProtocol.StatusAlarm, "the probe alarm");

                Assert.Equal(new GrblAlarm(GrblAlarm.ProbeInitialState, DuringProbeCycle: true), machine.Alarm);
                Assert.Equal(
                    ControllerConstants.ErrorProbeAlreadyTriggered, MachineWait.GetUnavailableReason(machine));

                Assert.Null(await MachineWait.UnlockAsync(machine));
                WebServerFixture.WaitUntil(() => MachineWait.IsIdle(machine), "Idle after the unlock");
                Assert.Null(machine.Alarm);
            }
            finally
            {
                machine.Disconnect();
            }
        }

        /// <summary>
        /// GRBL can restart still alarmed, but the named alarm is over: blaming the probe after
        /// a restart would send the operator to a magnet that is no longer the cause.
        /// </summary>
        [Fact]
        public void ARestartAfterTheProbeAlarm_ForgetsIt()
        {
            using var grbl = new FakeGrbl { ProbeInputTriggered = true };
            var machine = grbl.ConnectedMachine();
            try
            {
                var lines = RecordLines(machine);
                MachineWait.OpenProbeCycle(machine);
                machine.SendLine($"{GrblProtocol.CmdProbeToward} Z-5.000 F100.0");
                // The status word reads Alarm before the restart and never leaves it across it,
                // so only the banner can forget the code.
                WebServerFixture.WaitUntil(
                    () => machine.Alarm != null && machine.Status == GrblProtocol.StatusAlarm, "the probe alarm");

                grbl.ProbeInputTriggered = false;
                grbl.SimulateRestart(alarmed: true);
                WebServerFixture.WaitUntil(
                    () => lines.Any(l => l.StartsWith(BannerPrefix, StringComparison.Ordinal)), "the restart banner");

                Assert.Equal(GrblProtocol.StatusAlarm, machine.Status);
                Assert.Null(machine.Alarm);
            }
            finally
            {
                machine.Disconnect();
            }
        }

        /// <summary>
        /// GRBL sends only printable ASCII. A line holding anything else is dropped whole, so no
        /// terminal escape reaches a screen, and no noise is cleaned into an ok GRBL never sent.
        /// </summary>
        [Theory]
        [InlineData("[MSG:\u001b[2JCaution\u0007]")]
        [InlineData("[MSG:\u202ECaution\u00A0\u0663]")]
        [InlineData("o\u0000k")]
        public void ALineThatIsNotPrintableAscii_IsDropped(string foreign)
        {
            const string Next = "[MSG:Next]";
            using var grbl = new FakeGrbl();
            var machine = grbl.ConnectedMachine();
            try
            {
                var lines = RecordLines(machine);
                int garbledReported = 0;
                machine.NonFatalException += message =>
                {
                    if (message == Constants.ErrorGarbledLine)
                    {
                        Interlocked.Increment(ref garbledReported);
                    }
                };
                grbl.SimulateForeignLine(foreign);
                grbl.SimulateForeignLine(Next);

                WebServerFixture.WaitUntil(() => lines.Contains(Next), "the line after the dropped one");
                WebServerFixture.WaitUntil(() => Volatile.Read(ref garbledReported) == 1, "the dropped line to be reported");
                Assert.All(lines, l => Assert.True(l.All(c => c >= ' ' && c <= '~'), l));
                Assert.DoesNotContain(lines, l => l.StartsWith("[MSG:", StringComparison.Ordinal) && l.Contains("Caution"));
            }
            finally
            {
                machine.Disconnect();
            }
        }

        /// <summary>
        /// A line far longer than GRBL sends is dropped like a garbled one, without being held
        /// whole or parsed. This one, parsed as a status report, takes the pattern time that
        /// grows with the square of its length, and the reading thread that would run it also
        /// sends Stop.
        /// </summary>
        [Fact]
        public void ALineLongerThanGrblSends_IsDropped_AndReadingGoesOn()
        {
            const string Next = "[MSG:Next]";
            using var grbl = new FakeGrbl();
            var machine = grbl.ConnectedMachine();
            try
            {
                var lines = RecordLines(machine);
                grbl.SimulateForeignLine("<" + new string('a', 200_000));
                grbl.SimulateForeignLine(Next);

                WebServerFixture.WaitUntil(() => lines.Contains(Next), "the line after the long one");
                Assert.Single(lines, l => l == Constants.ErrorGarbledLine);
                Assert.True(machine.Connected);
            }
            finally
            {
                machine.Disconnect();
            }
        }

        public static TheoryData<string> NonFiniteStatuses => new()
        {
            "<Idle|MPos:NaN,0.000,0.000|FS:0,0>",
            "<Idle|MPos:0.000," + "1" + new string('0', 400) + ",0.000|FS:0,0>",
            "<Idle|MPos:0.000,0.000,0.000|WCO:Infinity,0.000,0.000>",
        };

        /// <summary>
        /// A position that is not finite fails every comparison a run makes against it, so an
        /// arrival is never confirmed. It is refused and the last position kept.
        /// </summary>
        [Theory]
        [MemberData(nameof(NonFiniteStatuses))]
        public void AStatusWithANonFinitePosition_IsRefused(string status)
        {
            const string Next = "[MSG:Next]";
            using var grbl = new FakeGrbl();
            var machine = grbl.ConnectedMachine();
            try
            {
                var lines = RecordLines(machine);
                bool everNonFinite = false;
                machine.PositionUpdateReceived += () =>
                {
                    if (!IsFinite(machine.MachinePosition) || !IsFinite(machine.WorkOffset))
                    {
                        everNonFinite = true;
                    }
                };
                grbl.SimulateForeignLine(status);
                grbl.SimulateForeignLine(Next);

                WebServerFixture.WaitUntil(() => lines.Contains(Next), "the line after the status");
                Assert.False(Volatile.Read(ref everNonFinite));
                Assert.Contains(lines, l => l != status && l.Contains(status, StringComparison.Ordinal));
            }
            finally
            {
                machine.Disconnect();
            }
        }

        [Fact]
        public void AProbeResultTooLargeToBeFinite_IsRefused()
        {
            string probeLine = "[PRB:1" + new string('0', 400) + ",0.000,0.000:1]";
            const string Next = "[MSG:Next]";
            using var grbl = new FakeGrbl();
            var machine = grbl.ConnectedMachine();
            try
            {
                var lines = RecordLines(machine);
                int probesFinished = 0;
                machine.ProbeFinished += (_, _) => Interlocked.Increment(ref probesFinished);
                grbl.SimulateForeignLine(probeLine);
                grbl.SimulateForeignLine(Next);

                WebServerFixture.WaitUntil(() => lines.Contains(Next), "the line after the probe result");
                Assert.Contains(string.Format(Constants.ErrorBadProbeLine, probeLine), lines);
                Assert.Equal(0, Volatile.Read(ref probesFinished));
            }
            finally
            {
                machine.Disconnect();
            }
        }

        [Fact]
        public void ASettingTooLargeToBeFinite_IsDropped()
        {
            string settingLine = $"${GrblProtocol.SettingMaxRateZ}=1" + new string('0', 400);
            const string Next = "[MSG:Next]";
            using var grbl = new FakeGrbl();
            var machine = grbl.ConnectedMachine();
            try
            {
                var lines = RecordLines(machine);
                grbl.SimulateForeignLine(settingLine);
                grbl.SimulateForeignLine(Next);

                WebServerFixture.WaitUntil(() => lines.Contains(Next), "the line after the setting");
                Assert.Single(lines, l => l == Constants.ErrorGarbledLine);
                Assert.DoesNotContain(settingLine, lines);
                Assert.True(machine.TopSpeeds is not { } speeds || double.IsFinite(speeds.Z));
            }
            finally
            {
                machine.Disconnect();
            }
        }

        private static bool IsFinite(Vector3 v) =>
            double.IsFinite(v.X) && double.IsFinite(v.Y) && double.IsFinite(v.Z);

        /// <summary>
        /// A run that sees Idle reads the probe input next, before the next report can arrive.
        /// The report that says Idle must already have set the input it carries.
        /// </summary>
        [Fact]
        public void AReportThatReadsIdle_HasSetItsProbeInputFirst()
        {
            using var grbl = new FakeGrbl();
            var machine = grbl.ConnectedMachine();
            try
            {
                grbl.SimulateMoving();
                WebServerFixture.WaitUntil(() => machine.Status == GrblProtocol.StatusRun, "Run");

                bool? inputWhenIdle = null;
                machine.StatusChanged += () =>
                {
                    if (machine.Status == GrblProtocol.StatusIdle)
                    {
                        inputWhenIdle ??= machine.PinStateProbe;
                    }
                };

                // One report carries both: Idle, and the input the stop left triggered.
                grbl.ProbeInputTriggered = true;
                grbl.SimulateStopped();
                WebServerFixture.WaitUntil(() => inputWhenIdle != null, "the report that reads Idle");

                Assert.True(inputWhenIdle, "Idle was published before the probe input of the same report");
            }
            finally
            {
                machine.Disconnect();
            }
        }

        /// <summary>
        /// A file's or a macro's probe runs with coppercli's probe cycle closed. Its ALARM:4 is
        /// recorded as outside the cycle, so the operator gets GRBL's sentence, not coppercli's.
        /// </summary>
        [Fact]
        public void AProbeAlarmWithNoProbeCycleOpen_IsNotBlamedOnATriggeredInput()
        {
            using var grbl = new FakeGrbl { ProbeInputTriggered = true };
            var machine = grbl.ConnectedMachine();
            try
            {
                machine.SendLine($"{GrblProtocol.CmdProbeToward} Z-5.000 F100.0");
                WebServerFixture.WaitUntil(
                    () => machine.Alarm != null && MachineWait.IsAlarm(machine), "the probe alarm");

                Assert.Equal(new GrblAlarm(GrblAlarm.ProbeInitialState, DuringProbeCycle: false), machine.Alarm);
                Assert.NotEqual(ControllerConstants.ErrorProbeAlreadyTriggered, MachineWait.GetUnavailableReason(machine));
            }
            finally
            {
                machine.Disconnect();
            }
        }

        /// <summary>
        /// The mirror of AReportThatReadsIdle_HasSetItsProbeInputFirst: a report with no Pn:
        /// field clears the input, as a lift off the setter does, before it reads Idle.
        /// </summary>
        [Fact]
        public void AReportThatReadsIdle_HasClearedItsProbeInputFirst()
        {
            using var grbl = new FakeGrbl { ProbeInputTriggered = true };
            var machine = grbl.ConnectedMachine();
            try
            {
                grbl.SimulateMoving();
                WebServerFixture.WaitUntil(
                    () => machine.Status == GrblProtocol.StatusRun && machine.PinStateProbe, "Run, with the input triggered");

                bool? inputWhenIdle = null;
                machine.StatusChanged += () =>
                {
                    if (machine.Status == GrblProtocol.StatusIdle)
                    {
                        inputWhenIdle ??= machine.PinStateProbe;
                    }
                };

                grbl.ProbeInputTriggered = false;
                grbl.SimulateStopped();
                WebServerFixture.WaitUntil(() => inputWhenIdle != null, "the report that reads Idle");

                Assert.False(inputWhenIdle, "Idle was published before the input of the same report was cleared");
            }
            finally
            {
                machine.Disconnect();
            }
        }
    }
}
