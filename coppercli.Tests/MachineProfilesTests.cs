using coppercli.Helpers;

namespace coppercli.Tests
{
    /// <summary>
    /// The profiles are read with YamlDotNet, and a load that fails returns no profiles at all,
    /// so a library change that broke reading would remove the tool setter without an error.
    /// </summary>
    public class MachineProfilesTests
    {
        private const string ProfileWithSetter = "nomad3";
        private const double ItsSetterX = -5.0;

        [Fact]
        public void TheBuiltInProfiles_Load_WithTheirToolSetter()
        {
            var setter = MachineProfiles.GetProfile(ProfileWithSetter)?.ToolSetter;

            Assert.NotNull(setter);
            Assert.Equal(ItsSetterX, setter!.X);
        }
    }
}
