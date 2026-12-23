using XboxGamingBarHelper.Services;
using Xunit;

namespace Shared.Tests
{
    public class BetaUpdateParserTests
    {
        [Fact]
        public void ParseBetaReleaseFeed_PicksNewestNonDraftPreReleaseWithBundle()
        {
            string feed = """
            [
              {
                "tag_name": "2.3-draft",
                "name": "Draft",
                "draft": true,
                "prerelease": true,
                "html_url": "https://github.com/Rulob/GoTweaks-Lite/releases/tag/2.3-draft",
                "assets": [
                  { "name": "GoTweaks_0.3.2999.0.msixbundle", "browser_download_url": "https://github.com/Rulob/GoTweaks-Lite/releases/download/2.3-draft/GoTweaks_0.3.2999.0.msixbundle" }
                ]
              },
              {
                "tag_name": "2.2",
                "name": "GoTweaks Lite 2.2",
                "draft": false,
                "prerelease": false,
                "html_url": "https://github.com/Rulob/GoTweaks-Lite/releases/tag/2.2",
                "assets": [
                  { "name": "GoTweaks_0.3.2800.0.msixbundle", "browser_download_url": "https://github.com/Rulob/GoTweaks-Lite/releases/download/2.2/GoTweaks_0.3.2800.0.msixbundle" }
                ]
              },
              {
                "tag_name": "2.3-beta3",
                "name": "GoTweaks Lite 2.3-beta3",
                "draft": false,
                "prerelease": true,
                "html_url": "https://github.com/Rulob/GoTweaks-Lite/releases/tag/2.3-beta3",
                "assets": [
                  { "name": "GoTweaks-Setup.exe", "browser_download_url": "https://github.com/Rulob/GoTweaks-Lite/releases/download/2.3-beta3/GoTweaks-Setup.exe" },
                  { "name": "GoTweaks_0.3.2764.0.msixbundle", "browser_download_url": "https://github.com/Rulob/GoTweaks-Lite/releases/download/2.3-beta3/GoTweaks_0.3.2764.0.msixbundle" }
                ]
              }
            ]
            """;

            var res = GoTweaksUpdateService.ParseBetaReleaseFeed(feed, "0.3.2763.0");
            Assert.False(res.CheckFailed);
            Assert.True(res.IsPreRelease);
            Assert.True(res.IsUpdateAvailable);
            Assert.Equal("2.3-beta3", res.LatestTag);
            Assert.Equal("0.3.2764.0", res.BundleVersion);
            Assert.Equal("GoTweaks_0.3.2764.0.msixbundle", res.AssetName);
            Assert.Contains("2.3-beta3/GoTweaks_0.3.2764.0.msixbundle", res.DownloadUrl);
        }

        [Fact]
        public void ParseBetaReleaseFeed_SameBuildVersion_ReportsUpToDate()
        {
            string feed = """
            [
              {
                "tag_name": "2.3-beta3",
                "draft": false,
                "prerelease": true,
                "assets": [
                  { "name": "GoTweaks_0.3.2764.0.msixbundle", "browser_download_url": "https://github.com/Rulob/GoTweaks-Lite/releases/download/2.3-beta3/GoTweaks_0.3.2764.0.msixbundle" }
                ]
              }
            ]
            """;

            var res = GoTweaksUpdateService.ParseBetaReleaseFeed(feed, "0.3.2764.0");
            Assert.False(res.CheckFailed);
            Assert.False(res.IsUpdateAvailable);
            Assert.Equal("2.3-beta3", res.LatestTag);
            Assert.Equal("0.3.2764.0", res.BundleVersion);
        }

        [Fact]
        public void ParseBetaReleaseFeed_OnlyStableReleases_ReturnsNoPreRelease()
        {
            string feed = """
            [
              {
                "tag_name": "2.2",
                "draft": false,
                "prerelease": false,
                "assets": [
                  { "name": "GoTweaks_0.3.2760.0.msixbundle", "browser_download_url": "https://github.com/Rulob/GoTweaks-Lite/releases/download/2.2/GoTweaks_0.3.2760.0.msixbundle" }
                ]
              }
            ]
            """;

            var res = GoTweaksUpdateService.ParseBetaReleaseFeed(feed, "0.3.2750.0");
            Assert.False(res.CheckFailed);
            Assert.False(res.IsUpdateAvailable);
            Assert.Equal(string.Empty, res.LatestTag);
        }
    }
}
