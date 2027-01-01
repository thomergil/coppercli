using coppercli.Core.Util;

namespace coppercli.Tests
{
    /// <summary>
    /// The terminal exits on the proxy's takeover notice. Over a serial port no proxy is
    /// there to send it, so the same line from the device there must not end the session.
    /// </summary>
    public class TakeoverNoticeTests
    {
        [Fact]
        public void TheProxysNotice_OverTheNetwork_IsATakeover()
        {
            Assert.True(Program.IsTakeoverNotice(Constants.ProxyForceDisconnect.TrimEnd(), networkConnection: true));
        }

        [Fact]
        public void TheSameLine_OverASerialPort_IsNot()
        {
            Assert.False(Program.IsTakeoverNotice(Constants.ProxyForceDisconnect.TrimEnd(), networkConnection: false));
        }

        [Fact]
        public void AnyOtherLine_IsNot()
        {
            Assert.False(Program.IsTakeoverNotice(GrblProtocol.ResponseOk, networkConnection: true));
        }
    }
}
