namespace coppercli.Core.Communication
{
    /// <summary>
    /// An alarm GRBL announced with ALARM:N, and whether coppercli's probe cycle was open when
    /// it fired. The same code can mean opposite things: ALARM:4 from coppercli's probe, which
    /// probes toward the work, means the input was already triggered, and from a file's G38.4
    /// or G38.5, which probe away, that it was not.
    /// </summary>
    public sealed record GrblAlarm(int Code, bool DuringProbeCycle)
    {
        /// <summary>GRBL ALARM:4 - the probe input was not in the state its cycle starts from.</summary>
        public const int ProbeInitialState = 4;

        /// <summary>
        /// coppercli's own probe started from a triggered input. coppercli probes only toward
        /// the work (<see cref="Util.GrblProtocol.CmdProbeToward"/>), which must start clear.
        /// </summary>
        public bool ProbeStartedTriggered => Code == ProbeInitialState && DuringProbeCycle;
    }
}
