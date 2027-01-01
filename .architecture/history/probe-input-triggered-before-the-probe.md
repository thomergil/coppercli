# Probe input already triggered when a probe starts — 2026-12-31

**Trigger:** a real job stopped at an M6 tool change. A magnet touching the probe held
GRBL's probe input triggered (`Pn:P`) from before milling. At the tool setter coppercli sent
`G38.3`; GRBL answered `ALARM:4` (probe not in its initial state). The operator saw only
"Machine not accepting moves. Check door, alarm and sleep."; the terminal logged "Tool change
aborted by user" and cleared the error off the screen.

**Cause:** coppercli kept no record of which alarm GRBL raised, so every unavailable machine
got the same generic words. The tool change returned false for both a failure and an operator
abort, so the terminal reported a failure as an abort.

**Decisions:**
- `IMachine.Alarm` (`GrblAlarm`: `Code`, `DuringProbeCycle`) records the `ALARM:N` line.
  `DuringProbeCycle` = `Mode == Probe`, read before the mode resets. Cleared when the status
  leaves Alarm, on `[MSG:Caution: Unlocked]` (`GrblProtocol.ResponseUnlocked`), at the
  restart banner, on Disconnect. `MachineWait.IsAlarm` is true for a recorded alarm before the
  status reads Alarm: after a hard/soft limit GRBL answers no status query until reset.
- `ALARM:4` means opposite things depending on the probe direction. coppercli probes only toward the work, so
  `ALARM:4` during its own probe cycle = input already triggered
  (`ErrorProbeAlreadyTriggered`); a file's `G38.4/5` `ALARM:4` = input was clear.
- `MachineWait.GetUnavailableReason` is the one place an unavailable machine becomes words:
  the named alarm (GRBL's CSV sentence, or the probe case above), else
  `ErrorMachineNotResponding`. The watchdog in `AwaitReplyOrTimeoutAsync` latches the reason
  when it fires, because a later read may find the alarm already cleared.
- `IMachine.PinStateProbe` is the `Pn:` P reading after GRBL applies its probe-pin invert setting (`$6`): the input GRBL tests at
  a probe's start. `MachineWait.RequireProbeClear` reads it, and is valid only with the
  machine stopped where the probe starts. Called: first height-map point (after the run's
  retract), `ProbeZSingleAsync`, tool setter after its first lift
  (`ErrorToolSetterStillPressed`).
- Before each tool-setter probe `ToolChangeController` asks the operator to clear the input
  (phase `WaitingForProbeClear`, Continue/Abort via `AskContinueOrAbortAsync`, shared by all
  three tool-change prompts) and loops until clear. It waits for the reading through
  `WaitForProbeReadingToCatchUpAsync`. The probe input, like the door switch, is set by the
  operator and answered by no command, so waiting up to `SwitchReadingCatchUpReports` status
  reports for the reading to change is allowed for it.
- `Machine.ParseStatus` publishes pins and position, then the state word, then increments
  `StatusReportCount`. A wait that sees Idle or a new report therefore reads that report's pins.
- `ProbeZSingleAsync`: refuses an unavailable machine at once; opens the probe cycle before
  its steady-Idle wait (`SettleTimeoutMs`, `stopWhenUnavailable: true`), so the server's busy
  checks see the probe during the wait; after the wait refuses if the cycle closed (reset or
  alarm); a cancel or failure while not Idle stops and lifts.
- A tool-setter probe with no contact throws `ErrorToolSetterNoContact` (Failed, cleanup
  lift). False from `HandleToolChangeAsync` now means only an operator abort.
  `MillMenu.RunToolChangeController` returns the end `ControllerState` and, whenever the tool
  change did not complete, shows every `ControllerError` it emitted, in order, waiting for
  Enter (`MenuHelpers.ShowRunErrorAndWait`). The mill screen's end-of-run error also waits for Enter.
- No probe-input check during milling: the input is irrelevant while cutting (Thomer,
  2026-12-31).

**Dead ends:**
- A pin check before every height-map probe. Each later `G38.3` is queued behind its buffered
  retract and rapid, so the reading at send time still shows the previous touch (the log showed `Pn:P`
  clearing ~30 ms after the next probe was sent). GRBL's `ALARM:4` is the guard there.
- Clearing the alarm only when the status leaves Alarm. GRBL can restart still alarmed
  (banner), and GRBL can accept an `$X` before any status report reads Alarm (unlock message).
- Running the single probe's steady-Idle wait before opening the probe cycle. The server's busy
  checks then accept a jog or a mill start during the wait.

**Test doubles:** `MockMachine`/`FakeMachine` model Probe mode for `ProbeStart`/`ProbeStop`
and clear `Alarm` as `Machine` does. `FakeGrbl.ProbeInputTriggered` reports `Pn:P`; `G38.2/3`
alarm when the input starts triggered, `G38.4/5` when it starts clear (`ALARM:4`, then `ok`); `SimulateStopped`; `$X`
from Alarm sends `ResponseUnlocked`.

**Rules:** `probe-input-read-where-the-probe-starts` (new); `grbl-answers-its-own-commands`
(catch-up amended to operator-set inputs).

**Touches:** interface `controllers → machine` v11, interface `machine → GRBL` v7, interface
`ui → controllers` v9, rule `probe-input-read-where-the-probe-starts`, rule
`grbl-answers-its-own-commands`, rule `fail-safe-on-uncertainty`, `IMachine.PinStateProbe`,
`IMachine.Alarm`, `coppercli.Core/Communication/GrblAlarm.cs`,
`MachineWait.GetUnavailableReason`, `MachineWait.RequireProbeClear`,
`MachineWait.WaitForReadingToCatchUpAsync`, `ProbeController.ProbeZSingleAsync`,
`ToolChangeController`, `ToolChangePhase.WaitingForProbeClear`, `MillMenu.RunToolChangeController`,
`coppercli.Tests/Fakes/`.
