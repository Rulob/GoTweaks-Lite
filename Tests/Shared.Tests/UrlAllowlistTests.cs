using XboxGamingBarHelper.Services;
using Xunit;

namespace Shared.Tests
{
    public class UrlAllowlistTests
    {
        [Theory]
        [InlineData("lenovo.com", true)]
        [InlineData("download.lenovo.com", true)]
        [InlineData("PCSUPPORT.LENOVO.COM", true)]
        [InlineData("evillenovo.com", false)]
        [InlineData("not-lenovo.com", false)]
        [InlineData("lenovo.com.attacker.net", false)]
        [InlineData("", false)]
        public void LenovoHostAllowlist_RejectsLookalikes(string host, bool expected)
        {
            Assert.Equal(expected, LenovoDriverCheckService.IsTrustedLenovoHost(host));
        }

        [Theory]
        [InlineData("github.com", true)]
        [InlineData("api.github.com", true)]
        [InlineData("objects.githubusercontent.com", true)]
        [InlineData("RELEASE-ASSETS.GITHUBUSERCONTENT.COM", true)]
        [InlineData("evilgithub.com", false)]
        [InlineData("notgithubusercontent.com", false)]
        [InlineData("github.com.evil.org", false)]
        [InlineData("", false)]
        public void GitHubHostAllowlist_RejectsLookalikes(string host, bool expected)
        {
            Assert.Equal(expected, GoTweaksUpdateService.IsTrustedGitHubHost(host));
        }
    }
}
