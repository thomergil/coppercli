using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using coppercli.Core.Controllers;
using coppercli.Core.Util;
using coppercli.Tests.Fakes;
using Xunit;
using static coppercli.Core.Communication.Machine;
using static coppercli.Core.Controllers.ControllerConstants;
using static coppercli.Core.Util.GrblProtocol;

namespace coppercli.Tests
{
    // ToolChangeController: the constructor guards, the defaults on ToolChangeInfo,
    // ToolSetterConfig and ToolChangeOptions, and HandleToolChangeAsync driven through the
    // enclosure door. M6 has no reference implementation in OpenCNCPilot, so the GRBL door
    // behavior these tests rely on comes from DoorModel, which MockMachine shares with the
    // other doubles.
    [Collection(TimingSensitiveCollection.Name)]
    public class ToolChangeControllerTests
    {
        /// <summary>The enclosure prompt has an empty Title, so this stands in for one.</summary>
        private const string DoorLabel = "<door>";

        /// <summary>How far the tool lifts off CreateController's setter after each touch, in mm.</summary>
        private const double SetterRetract = 1.0;

        private static MockMachine CreateMockMachine()
        {
            return new MockMachine
            {
                Status = "Idle",
                Connected = true,
                Mode = OperatingMode.Manual,
                MachinePosition = new Vector3(-50, -50, -5),
                WorkPosition = new Vector3(0, 0, 0),
                WorkOffset = new Vector3(-50, -50, -5)
            };
        }

        private static ToolChangeController CreateController(
            MockMachine machine,
            bool hasToolSetter = false,
            (double X, double? Y)? toolSetterPos = null)
        {
            return new ToolChangeController(
                machine,
                () => hasToolSetter,
                () => toolSetterPos,
                () => hasToolSetter ? new ToolSetterConfig
                {
                    X = toolSetterPos?.X ?? 0,
                    Y = toolSetterPos?.Y,
                    ProbeDepth = 50,
                    FastFeed = 200,
                    SlowFeed = 20,
                    Retract = SetterRetract
                } : null);
        }

        private static ToolChangeInfo CreateToolChangeInfo(int toolNumber = 1)
        {
            return new ToolChangeInfo(
                toolNumber,
                $"Tool {toolNumber}",
                new Vector3(0, 0, 0),
                10);
        }

        [Fact]
        public void Constructor_WithNullMachine_Throws()
        {
            Assert.Throws<ArgumentNullException>(() =>
                new ToolChangeController(
                    null!,
                    () => false,
                    () => null,
                    () => null));
        }

        [Fact]
        public void Constructor_WithNullHasToolSetter_Throws()
        {
            using var machine = CreateMockMachine();
            Assert.Throws<ArgumentNullException>(() =>
                new ToolChangeController(
                    machine,
                    null!,
                    () => null,
                    () => null));
        }

        [Fact]
        public void Constructor_WithNullGetPosition_Throws()
        {
            using var machine = CreateMockMachine();
            Assert.Throws<ArgumentNullException>(() =>
                new ToolChangeController(
                    machine,
                    () => false,
                    null!,
                    () => null));
        }

        [Fact]
        public void Constructor_WithNullGetConfig_Throws()
        {
            using var machine = CreateMockMachine();
            Assert.Throws<ArgumentNullException>(() =>
                new ToolChangeController(
                    machine,
                    () => false,
                    () => null,
                    null!));
        }

        [Fact]
        public void NewController_HasIdleState()
        {
            using var machine = CreateMockMachine();
            var controller = CreateController(machine);

            Assert.Equal(ControllerState.Idle, controller.State);
            Assert.Equal(ToolChangePhase.NotStarted, controller.Phase);
        }

        [Fact]
        public void NewController_HasNoCurrentToolChange()
        {
            using var machine = CreateMockMachine();
            var controller = CreateController(machine);

            Assert.Null(controller.CurrentToolChange);
        }

        [Fact]
        public void HasToolSetter_DelegatesToFunction()
        {
            using var machine = CreateMockMachine();
            bool hasSetter = true;

            var controller = new ToolChangeController(
                machine,
                () => hasSetter,
                () => (-100, -50),
                () => null);

            Assert.True(controller.HasToolSetter);

            hasSetter = false;
            Assert.False(controller.HasToolSetter);
        }

        [Fact]
        public void WithToolSetter_HasToolSetterReturnsTrue()
        {
            using var machine = CreateMockMachine();
            var controller = CreateController(machine, hasToolSetter: true, toolSetterPos: (-100, -50));

            Assert.True(controller.HasToolSetter);
        }

        [Fact]
        public void WithoutToolSetter_HasToolSetterReturnsFalse()
        {
            using var machine = CreateMockMachine();
            var controller = CreateController(machine, hasToolSetter: false);

            Assert.False(controller.HasToolSetter);
        }

        [Fact]
        public void Reset_OnAnIdleController_LeavesItIdle()
        {
            using var machine = CreateMockMachine();
            var controller = CreateController(machine);

            controller.Reset();

            Assert.Equal(ControllerState.Idle, controller.State);
        }

        [Fact]
        public void ToolChangeInfo_CreatedWithAllFields()
        {
            var returnPos = new Vector3(10, 20, 30);
            var info = new ToolChangeInfo(5, "Drill Bit", returnPos, 42);

            Assert.Equal(5, info.ToolNumber);
            Assert.Equal("Drill Bit", info.ToolName);
            Assert.Equal(returnPos, info.ReturnPosition);
            Assert.Equal(42, info.LineNumber);
        }

        [Fact]
        public void ToolChangeInfo_WithNullToolName_IsValid()
        {
            var info = new ToolChangeInfo(1, null, new Vector3(), 0);

            Assert.Null(info.ToolName);
        }

        [Fact]
        public void ToolSetterConfig_AllPropertiesSettable()
        {
            var config = new ToolSetterConfig
            {
                X = -100.5,
                Y = -75.0,
                ProbeDepth = 50,
                FastFeed = 200,
                SlowFeed = 20,
                Retract = 1.0
            };

            Assert.Equal(-100.5, config.X);
            Assert.Equal(-75.0, config.Y);
            Assert.Equal(50, config.ProbeDepth);
            Assert.Equal(200, config.FastFeed);
            Assert.Equal(20, config.SlowFeed);
            Assert.Equal(1.0, config.Retract);
        }

        [Fact]
        public void ToolSetterConfig_NullableY()
        {
            var config = new ToolSetterConfig { X = -100 };

            Assert.Null(config.Y);
        }

        [Fact]
        public void ToolChangeOptions_HasDefaultValues()
        {
            var options = new ToolChangeOptions();

            Assert.Equal(5.0, options.ProbeMaxDepth);
            Assert.Equal(20.0, options.ProbeFeed);
            Assert.Equal(6.0, options.RetractHeight);
            Assert.Null(options.WorkAreaCenter);
        }

        [Fact]
        public void ToolChangeOptions_AllPropertiesSettable()
        {
            var center = new Vector3(10, 20, 0);
            var options = new ToolChangeOptions
            {
                ProbeMaxDepth = 10.0,
                ProbeFeed = 50.0,
                RetractHeight = 8.0,
                WorkAreaCenter = center
            };

            Assert.Equal(10.0, options.ProbeMaxDepth);
            Assert.Equal(50.0, options.ProbeFeed);
            Assert.Equal(8.0, options.RetractHeight);
            Assert.Equal(center, options.WorkAreaCenter);
        }

        [Fact]
        public void Controller_HasOptionsProperty()
        {
            using var machine = CreateMockMachine();
            var controller = CreateController(machine);

            Assert.NotNull(controller.Options);
            Assert.Equal(5.0, controller.Options.ProbeMaxDepth);
        }

        [Fact]
        public void Controller_OptionsCanBeSet()
        {
            using var machine = CreateMockMachine();
            var controller = CreateController(machine);

            controller.Options = new ToolChangeOptions
            {
                ProbeMaxDepth = 15.0,
                ProbeFeed = 75.0
            };

            Assert.Equal(15.0, controller.Options.ProbeMaxDepth);
            Assert.Equal(75.0, controller.Options.ProbeFeed);
        }

        // Reaching the tool means opening the enclosure, which leaves GRBL holding, and the
        // cycle start that releases the hold restarts the spindle. Closing the door before
        // pressing Continue is consent to that restart, so the hold is released without a
        // second prompt; if the door is still open then, the operator is prompted once it
        // closes.

        [Fact]
        public async Task ContinuingWithTheDoorAlreadyClosed_AsksOnce()
        {
            using var machine = CreateMockMachine();
            var controller = CreateController(machine);

            var prompts = new List<UserInputRequest>();
            controller.UserInputRequired += request =>
            {
                prompts.Add(request);

                if (prompts.Count == 1)
                {
                    machine.SimulateDoorClosedAndHolding();
                }
                request.OnResponse(OptionContinue);
            };

            await controller.HandleToolChangeAsync(CreateToolChangeInfo());

            Assert.DoesNotContain(prompts, p => p.IsDoorPrompt);
            Assert.Equal(1, machine.CycleStartCount);
            Assert.False(MachineWait.IsDoor(machine));
        }

        [Fact]
        public async Task ADoorStillOpenWhenTheyContinue_IsPutToTheOperator()
        {
            using var machine = CreateMockMachine();
            var controller = CreateController(machine);

            var prompts = new List<UserInputRequest>();
            controller.UserInputRequired += request =>
            {
                prompts.Add(request);

                if (prompts.Count == 1)
                {
                    machine.SimulateDoorOpen();
                }
                request.OnResponse(OptionContinue);
            };

            // DoorOpenPrompt is the progress message raised while the run waits for the door
            // to close, so this is where the operator closes it.
            controller.ProgressChanged += progress =>
            {
                if (progress.Message == ControllerConstants.DoorOpenPrompt)
                {
                    machine.SimulateDoorClosedAndHolding();
                }
            };

            await controller.HandleToolChangeAsync(CreateToolChangeInfo());

            var doorPrompt = Assert.Single(prompts, p => p.IsDoorPrompt);
            Assert.Equal(DoorHoldingPrompt, doorPrompt.Message);
            Assert.Equal(1, machine.CycleStartCount);
        }

        /// <summary>
        /// The zero-Z prompt has its own EnsureDoorClosedAsync call, so a door closed and
        /// holding when that prompt is answered is released there.
        /// </summary>
        [Fact]
        public async Task ZeroZPrompt_ReleasesTheDoorItWasAnsweredAt()
        {
            using var machine = CreateMockMachine();
            var controller = CreateController(machine);

            controller.UserInputRequired += request =>
            {
                if (request.Title == ToolChangeZeroZTitle)
                {
                    machine.SimulateDoorClosedAndHolding();
                }
                request.OnResponse(OptionContinue);
            };

            await controller.HandleToolChangeAsync(CreateToolChangeInfo());

            Assert.Equal(1, machine.CycleStartCount);
            Assert.False(MachineWait.IsDoor(machine));
        }

        /// <summary>
        /// The tool-change prompt has its own EnsureDoorClosedAsync call. Without a case that
        /// reaches only this one, either call could be deleted and the other would cover it.
        /// </summary>
        [Fact]
        public async Task ToolChangePrompt_ReleasesTheDoorBeforeTheZeroZPrompt()
        {
            using var machine = CreateMockMachine();
            var controller = CreateController(machine);

            int cycleStartsBeforeZeroZ = -1;
            controller.UserInputRequired += request =>
            {
                if (request.Title == ToolChangePromptTitle)
                {
                    machine.SimulateDoorClosedAndHolding();
                }
                else if (request.Title == ToolChangeZeroZTitle)
                {
                    cycleStartsBeforeZeroZ = machine.CycleStartCount;
                }
                request.OnResponse(OptionContinue);
            };

            await controller.HandleToolChangeAsync(CreateToolChangeInfo());

            Assert.Equal(1, cycleStartsBeforeZeroZ);
            Assert.Equal(1, machine.CycleStartCount);
        }

        [Fact]
        public async Task AbandoningTheDoorPrompt_CancelsTheToolChange()
        {
            using var machine = CreateMockMachine();
            var controller = CreateController(machine);

            var errors = new List<ControllerError>();
            controller.ErrorOccurred += errors.Add;

            controller.UserInputRequired += request =>
            {
                if (request.IsDoorPrompt)
                {
                    request.OnResponse(OptionAbort);
                    return;
                }

                // Answering with the enclosure open is what raises the door prompt this test
                // abandons.
                machine.SimulateDoorOpen();
                request.OnResponse(OptionContinue);
            };

            controller.ProgressChanged += progress =>
            {
                if (progress.Message == ControllerConstants.DoorOpenPrompt)
                {
                    machine.SimulateDoorClosedAndHolding();
                }
            };

            var toolChange = controller.HandleToolChangeAsync(CreateToolChangeInfo());

            // The door it abandons never closes, so a version that stopped aborting would hang
            // the suite instead of failing it.
            Assert.Same(
                toolChange,
                await Task.WhenAny(toolChange, Task.Delay(ControllerConstants.DoorResumeTimeoutMs)));

            Assert.False(await toolChange);
            Assert.Equal(0, machine.CycleStartCount);

            // Stopped at the door: the soft reset cleared the hold, so the tool's position is
            // unknown.
            Assert.Contains(
                errors, e => e.Message == ControllerConstants.ErrorStopRetractFailed);

            // The abort happens with the machine still holding, so a retract queued now would
            // run when the hold is released. The one G53 Z move is the clearance raise at the
            // start; cleanup must not add a second.
            Assert.Equal(1, machine.SentCommands.Count(
                c => c.Contains(CmdMachineCoords) && c.Contains("Z")));
        }

        /// <summary>
        /// The probe onto the setter goes straight down from wherever the tool is. Sent before
        /// the rapid is confirmed finished, it would come down beside the setter.
        /// </summary>
        [Fact]
        public async Task TheSetterProbe_WaitsForTheToolToReachTheSetter()
        {
            using var machine = CreateMockMachine();
            var setter = (X: -100.0, Y: (double?)-50.0);
            var controller = CreateController(machine, hasToolSetter: true, toolSetterPos: setter);

            // The clearance raise lands; the rapid to the setter is accepted and takes its time.
            bool probeBeforeArrival = false;
            machine.LineSent += line =>
            {
                if (line.StartsWith($"{CmdMachineCoords} {CmdRapidMove} Z", StringComparison.Ordinal))
                {
                    machine.IgnoreMoves = true;
                }
                else if (line.StartsWith(CmdProbeToward, StringComparison.Ordinal))
                {
                    probeBeforeArrival |= Math.Abs(machine.MachinePosition.X - setter.X) >= Constants.PositionToleranceMm;
                    machine.SimulateProbeFinished(new Vector3(), false);
                }
            };
            controller.UserInputRequired += request => request.OnResponse(OptionAbort);

            var toolChange = controller.HandleToolChangeAsync(CreateToolChangeInfo());

            await Task.Delay(500);
            Assert.Equal(0, machine.ProbeStartCount);

            machine.MachinePosition = new Vector3(setter.X, setter.Y!.Value, machine.MachinePosition.Z);
            machine.IgnoreMoves = false;
            await toolChange;

            Assert.Equal(1, machine.ProbeStartCount);
            Assert.False(probeBeforeArrival);
        }

        /// <summary>
        /// A probe started from a triggered input makes GRBL alarm, which ends the job and
        /// loses the homed position. At the setter the tool stands where the probe starts, so
        /// the run asks the operator to clear the input first, reads it again after each
        /// answer, and probes only once it reads clear.
        /// </summary>
        [Fact]
        public async Task ATriggeredProbeInput_IsClearedBeforeTheSetterProbe()
        {
            using var machine = CreateMockMachine();
            machine.PinStateProbe = true;
            var setter = (X: -100.0, Y: (double?)-50.0);
            var controller = CreateController(machine, hasToolSetter: true, toolSetterPos: setter);

            int probesSentWhileTriggered = 0;
            machine.LineSent += line =>
            {
                if (line.StartsWith(CmdProbeToward, StringComparison.Ordinal))
                {
                    probesSentWhileTriggered += machine.PinStateProbe ? 1 : 0;
                    machine.LastProbePosMachine = new Vector3(setter.X, setter.Y!.Value, -20);
                    machine.SimulateProbeFinished(new Vector3(), true);
                }
            };

            var prompts = new List<(string Title, ToolChangePhase Phase, int ProbesStarted)>();
            controller.UserInputRequired += request =>
            {
                prompts.Add((request.Title, controller.Phase, machine.ProbeStartCount));
                if (request.Title != ToolChangeProbeTriggeredTitle)
                {
                    // The tool-change prompt: the setter probe has run, which is all this tests.
                    request.OnResponse(OptionAbort);
                    return;
                }

                // The first Continue comes without the magnet moved, so the run must ask again.
                if (prompts.Count == 2)
                {
                    machine.PinStateProbe = false;
                }
                request.OnResponse(OptionContinue);
            };

            Assert.False(await controller.HandleToolChangeAsync(CreateToolChangeInfo()));

            Assert.Equal(
                new[] { ToolChangeProbeTriggeredTitle, ToolChangeProbeTriggeredTitle, ToolChangePromptTitle },
                prompts.Select(p => p.Title));
            Assert.All(prompts.Take(2), p =>
            {
                Assert.Equal(ToolChangePhase.WaitingForProbeClear, p.Phase);
                Assert.Equal(0, p.ProbesStarted);
            });
            Assert.Equal(0, probesSentWhileTriggered);
            Assert.True(machine.ProbeStartCount > 0, "the setter probe never ran once the input cleared");
        }

        /// <summary>Abort at that prompt is the operator's abort, and nothing is probed.</summary>
        [Fact]
        public async Task AbortingTheProbeInputPrompt_CancelsWithoutProbing()
        {
            using var machine = CreateMockMachine();
            machine.PinStateProbe = true;
            var controller = CreateController(
                machine, hasToolSetter: true, toolSetterPos: (X: -100.0, Y: (double?)-50.0));
            controller.UserInputRequired += request => request.OnResponse(OptionAbort);

            Assert.False(await controller.HandleToolChangeAsync(CreateToolChangeInfo()));

            Assert.Equal(ControllerState.Cancelled, controller.State);
            Assert.Equal(0, machine.ProbeStartCount);
        }

        /// <summary>
        /// A setter probe that finds nothing is a failure, not an abort: ended as Cancelled,
        /// both screens told the operator they had aborted, and the tool was left at the
        /// bottom of the probe with no lift.
        /// </summary>
        [Fact]
        public async Task ASetterProbeWithNoContact_FailsAndLifts()
        {
            using var machine = CreateMockMachine();
            var controller = CreateController(
                machine, hasToolSetter: true, toolSetterPos: (X: -100.0, Y: (double?)-50.0));

            int liftsBeforeProbe = -1;
            machine.LineSent += line =>
            {
                if (line.StartsWith(CmdProbeToward, StringComparison.Ordinal))
                {
                    liftsBeforeProbe = CountSafeClearanceLifts(machine);
                    machine.SimulateProbeFinished(new Vector3(), false);
                }
            };
            var errors = new List<ControllerError>();
            controller.ErrorOccurred += errors.Add;

            Assert.False(await controller.HandleToolChangeAsync(CreateToolChangeInfo()));

            Assert.Equal(ControllerState.Failed, controller.State);
            Assert.Contains(errors, e => e.Message == ErrorToolSetterNoContact);
            Assert.True(CountSafeClearanceLifts(machine) > liftsBeforeProbe, "no lift after the failed probe");
        }

        private static int CountSafeClearanceLifts(MockMachine machine) =>
            machine.SentCommands.Count(c =>
                c.StartsWith(CmdMachineCoords, StringComparison.Ordinal) && c.Contains(" Z"));

        /// <summary>
        /// The new tool is measured after the operator has had their hands in the machine, so
        /// a clip left on the bit is likeliest here; the run asks the operator to clear the
        /// input before that probe too.
        /// </summary>
        [Fact]
        public async Task ATriggeredInput_AtTheNewToolMeasure_IsClearedFirst()
        {
            using var machine = CreateMockMachine();
            var setter = (X: -100.0, Y: (double?)-50.0);
            var controller = CreateController(machine, hasToolSetter: true, toolSetterPos: setter);

            int probesSentWhileTriggered = 0;
            machine.LineSent += line =>
            {
                if (line.StartsWith(CmdProbeToward, StringComparison.Ordinal))
                {
                    probesSentWhileTriggered += machine.PinStateProbe ? 1 : 0;
                    machine.LastProbePosMachine = new Vector3(setter.X, setter.Y!.Value, -20);
                    machine.SimulateProbeFinished(new Vector3(), true);
                }
            };

            var titles = new List<string>();
            controller.UserInputRequired += request =>
            {
                titles.Add(request.Title);
                if (request.Title == ToolChangePromptTitle)
                {
                    // The operator fits the new bit and leaves the clip touching it.
                    machine.PinStateProbe = true;
                }
                else if (request.Title == ToolChangeProbeTriggeredTitle)
                {
                    machine.PinStateProbe = false;
                }
                request.OnResponse(OptionContinue);
            };

            Assert.True(await controller.HandleToolChangeAsync(CreateToolChangeInfo()));

            Assert.Equal(new[] { ToolChangePromptTitle, ToolChangeProbeTriggeredTitle }, titles);
            Assert.Equal(0, probesSentWhileTriggered);

            // Seek and slow probe for each tool: the new tool was measured once the input cleared.
            Assert.Equal(4, machine.SentCommands.Count(c => c.StartsWith(CmdProbeToward, StringComparison.Ordinal)));
        }

        /// <summary>
        /// The slow probe starts from the lift off the setter. A setter still pressed there
        /// would alarm with words that blame the magnet, so the run names the setter instead.
        /// </summary>
        [Fact]
        public async Task ASetterStillPressedAfterTheLift_FailsNamingTheSetter()
        {
            using var machine = CreateMockMachine();
            var setter = (X: -100.0, Y: (double?)-50.0);
            var controller = CreateController(machine, hasToolSetter: true, toolSetterPos: setter);

            int probesSent = 0;
            machine.LineSent += line =>
            {
                if (line.StartsWith(CmdProbeToward, StringComparison.Ordinal))
                {
                    probesSent++;
                    machine.LastProbePosMachine = new Vector3(setter.X, setter.Y!.Value, -20);
                    machine.SimulateProbeFinished(new Vector3(), true);

                    // The setter's switch does not release when the tool lifts.
                    machine.PinStateProbe = true;
                }
            };
            var errors = new List<ControllerError>();
            controller.ErrorOccurred += errors.Add;
            controller.UserInputRequired += request => request.OnResponse(OptionAbort);

            Assert.False(await controller.HandleToolChangeAsync(CreateToolChangeInfo()));

            Assert.Equal(ControllerState.Failed, controller.State);
            Assert.Contains(errors, e => e.Message == string.Format(ErrorToolSetterStillPressed, SetterRetract));
            Assert.Equal(1, probesSent);
        }

        /// <summary>
        /// The control for ASetterStillPressedAfterTheLift_FailsNamingTheSetter: the setter is
        /// pressed at contact and released by the lift, so a check made before the lift would
        /// fail every tool change.
        /// </summary>
        [Fact]
        public async Task ASetterThatReleasesOnTheLift_IsMeasuredWithBothProbes()
        {
            using var machine = CreateMockMachine();
            var setter = (X: -100.0, Y: (double?)-50.0);
            var controller = CreateController(machine, hasToolSetter: true, toolSetterPos: setter);

            int probesSent = 0;
            machine.LineSent += line =>
            {
                if (line.StartsWith(CmdProbeToward, StringComparison.Ordinal))
                {
                    probesSent++;
                    machine.LastProbePosMachine = new Vector3(setter.X, setter.Y!.Value, -20);
                    machine.SimulateProbeFinished(new Vector3(), true);
                    machine.PinStateProbe = true;
                }
                else if (machine.PinStateProbe
                    && line.StartsWith(CmdMachineCoords, StringComparison.Ordinal) && line.Contains(" Z"))
                {
                    // The setter releases once the tool has risen, not when the lift is sent.
                    machine.Status = StatusRun;
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(StatusPoll.IntervalMs * 3);
                        machine.PinStateProbe = false;
                        machine.Status = StatusIdle;
                    });
                }
            };
            var errors = new List<ControllerError>();
            controller.ErrorOccurred += errors.Add;
            controller.UserInputRequired += request => request.OnResponse(OptionAbort);

            await controller.HandleToolChangeAsync(CreateToolChangeInfo());

            Assert.Empty(errors);
            Assert.Equal(2, probesSent);
        }

        /// <summary>
        /// The input arrives on the status poll, so the report in hand when the operator answers
        /// predates them clearing it. The run waits for the reading to catch up rather than
        /// asking again at once.
        /// </summary>
        [Fact]
        public async Task AContinueJustAfterClearingTheInput_IsNotAskedAgain()
        {
            using var machine = CreateMockMachine();
            machine.PinStateProbe = true;
            var setter = (X: -100.0, Y: (double?)-50.0);
            var controller = CreateController(machine, hasToolSetter: true, toolSetterPos: setter);
            machine.LineSent += line =>
            {
                if (line.StartsWith(CmdProbeToward, StringComparison.Ordinal))
                {
                    machine.LastProbePosMachine = new Vector3(setter.X, setter.Y!.Value, -20);
                    machine.SimulateProbeFinished(new Vector3(), true);
                }
            };

            var titles = new List<string>();
            controller.UserInputRequired += request =>
            {
                titles.Add(request.Title);
                if (request.Title != ToolChangeProbeTriggeredTitle)
                {
                    request.OnResponse(OptionAbort);
                    return;
                }

                // The next report, not the one in hand, shows the input clear. GRBL goes quiet
                // until then, so the wait cannot count its reports out first on a slow run.
                machine.Poll.Answering = false;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(StatusPoll.IntervalMs);
                    machine.PinStateProbe = false;
                    machine.Poll.Answering = true;
                });
                request.OnResponse(OptionContinue);
            };

            await controller.HandleToolChangeAsync(CreateToolChangeInfo());

            Assert.Equal(new[] { ToolChangeProbeTriggeredTitle, ToolChangePromptTitle }, titles);
        }
    }
}
