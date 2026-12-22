using Shared.Data;
using Xunit;

namespace Shared.Tests
{
    public class GameIdTests
    {
        [Fact]
        public void GameId_Equality_HandlesNullPathsAndNames()
        {
            Assert.True(new GameId("Halo", null) == new GameId("Halo", null));
            Assert.True(new GameId(null, @"C:\Games\a.exe") == new GameId(null, @"C:\Games\a.exe"));
            Assert.True(new GameId(null, null) == new GameId(null, null));
            Assert.False(new GameId("Halo", null) == new GameId("Doom", null));
            Assert.False(new GameId("Halo", @"C:\a.exe") == new GameId("Halo", null));
        }

        [Fact]
        public void TrackedGame_DefaultStruct_EqualityAndHashCodeDoNotThrow()
        {
            var a = default(TrackedGame);
            var b = default(TrackedGame);
            Assert.True(a == b);
            Assert.Equal(0, a.GetHashCode());
        }

        [Fact]
        public void GameProfile_DistinguishesUndockedGlobalAndEgpuGlobal()
        {
            var undocked = new GameProfile(GameProfile.GLOBAL_PROFILE_NAME, GameProfile.GLOBAL_PROFILE_NAME, false, 20, true, 80, 100, 5, null, null);
            var egpu = new GameProfile(GameProfile.EGPU_GLOBAL_PROFILE_NAME, GameProfile.EGPU_GLOBAL_PROFILE_NAME, false, 30, true, 0, 100, 5, null, null);
            var game = new GameProfile("Cyberpunk 2077", @"C:\Games\Cyberpunk2077.exe", true, 25, true, 50, 100, 5, null, null);

            Assert.True(undocked.IsGlobalProfile);
            Assert.False(undocked.IsEgpuGlobalProfile);
            Assert.True(undocked.IsAnyGlobalProfile);
            Assert.False(undocked.Use);

            Assert.False(egpu.IsGlobalProfile);
            Assert.True(egpu.IsEgpuGlobalProfile);
            Assert.True(egpu.IsAnyGlobalProfile);
            Assert.False(egpu.Use);

            Assert.False(game.IsGlobalProfile);
            Assert.False(game.IsEgpuGlobalProfile);
            Assert.False(game.IsAnyGlobalProfile);
            Assert.True(game.Use);
        }
    }
}
