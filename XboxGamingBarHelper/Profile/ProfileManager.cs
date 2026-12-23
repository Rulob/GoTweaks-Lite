using NLog;
using Shared.Data;
using Shared.Utilities;
using System;
using System.Collections.Generic;
using System.IO;
using Windows.Storage;
using XboxGamingBarHelper.Core;

namespace XboxGamingBarHelper.Profile
{
    internal class ProfileManager : Manager
    {
        private const string PROFILE_FOLDER_NAME = "profiles";
        private const string XML_EXTENSION = ".xml";

        /// <summary>
        /// Package family name for constructing LocalState path when running outside MSIX
        /// </summary>
        private const string PACKAGE_FAMILY_NAME = Shared.Constants.PackageConstants.PackageFamilyName;

        /// <summary>
        /// Cached local folder path (works both in MSIX and elevated contexts)
        /// </summary>
        private static string _localFolderPath;

        /// <summary>
        /// Gets the local folder path, falling back to a known path when running outside MSIX
        /// </summary>
        private static string GetLocalFolderPath()
        {
            if (_localFolderPath != null)
                return _localFolderPath;

            try
            {
                _localFolderPath = ApplicationData.Current.LocalFolder.Path;
            }
            catch (Exception)
            {
                // Running outside MSIX (elevated via scheduled task). On .NET Framework this was an
                // InvalidOperationException; the .NET 10 WinRT projection (1.9.9) reports "no package
                // identity" as a COMException, so catch any.
                // Use the same path that MSIX would use
                _localFolderPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Packages",
                    PACKAGE_FAMILY_NAME,
                    "LocalState"
                );
                Logger.Info($"Using fallback LocalFolder path: {_localFolderPath}");
            }

            return _localFolderPath;
        }

        public GameProfile GlobalProfile;
        public GameProfile EgpuGlobalProfile;

        private readonly Dictionary<GameId, GameProfile> gameProfiles;
        public IReadOnlyDictionary<GameId, GameProfile> GameProfiles
        {
            get { return gameProfiles; }
        }

        private readonly PerGameProfileProperty perGameProfile;
        public PerGameProfileProperty PerGameProfile
        {
            get { return  perGameProfile; }
        }

        private readonly GameProfileProperty currentProfile;
        public GameProfileProperty CurrentProfile
        {
            get { return currentProfile; }
        }

        private readonly DeleteGameProfileProperty deleteGameProfile;
        public DeleteGameProfileProperty DeleteGameProfile
        {
            get { return deleteGameProfile; }
        }

        private readonly EgpuConnectedProperty egpuConnected;
        public EgpuConnectedProperty EgpuConnected => egpuConnected;

        private readonly EgpuProfileEnabledProperty egpuProfileEnabled;
        public EgpuProfileEnabledProperty EgpuProfileEnabled => egpuProfileEnabled;

        private readonly EgpuNameProperty egpuName;
        public EgpuNameProperty EgpuName => egpuName;

        /// <summary>
        /// True when an eGPU is connected AND the user has eGPU Global Profile override enabled.
        /// While true, the eGPU Global Profile overrides both undocked Global and all per-game profiles.
        /// </summary>
        public bool IsEgpuOverrideActive => egpuConnected.Value && egpuProfileEnabled.Value;

        private int egpuPollTick;
        private int egpuDisconnectMisses;
        private const int EgpuPollEveryTicks = 2; // ~2 s on the 1 Hz main loop
        private const int EgpuDisconnectDebounceMisses = 2; // ~4 s before reverting to undocked profiles

        public ProfileManager() : base()
        {
            gameProfiles = new Dictionary<GameId, GameProfile>();

            Logger.Info("Initialize global profile.");
            // Load global profile.
            var globalProfilePath = GetGlobalProfilePath();
            if (!File.Exists(globalProfilePath))
            {
                // Create global profile path when it's not previously exist.
                GlobalProfile = new GameProfile(GameProfile.GLOBAL_PROFILE_NAME, GameProfile.GLOBAL_PROFILE_NAME, true, 25, true, 80, 100, 5, globalProfilePath, gameProfiles);
                GlobalProfile.Save();
            }
            else
            {
                var loadedGlobal = XmlHelper.FromXMLFile<GameProfile>(globalProfilePath);
                if (loadedGlobal.IsValid())
                {
                    GlobalProfile = loadedGlobal;
                    GlobalProfile.Path = globalProfilePath;
                    GlobalProfile.Cache = gameProfiles;
                }
                else
                {
                    Logger.Warn($"Global profile at '{globalProfilePath}' was invalid/unreadable; recreating defaults.");
                    GlobalProfile = new GameProfile(GameProfile.GLOBAL_PROFILE_NAME, GameProfile.GLOBAL_PROFILE_NAME, true, 25, true, 80, 100, 5, globalProfilePath, gameProfiles);
                    GlobalProfile.Save();
                }
            }

            Logger.Info("Initialize eGPU global profile.");
            var egpuProfilePath = GetEgpuGlobalProfilePath();
            if (!File.Exists(egpuProfilePath))
            {
                EgpuGlobalProfile = CreateDefaultEgpuProfile(egpuProfilePath);
                EgpuGlobalProfile.Save();
            }
            else
            {
                var loadedEgpu = XmlHelper.FromXMLFile<GameProfile>(egpuProfilePath);
                if (loadedEgpu.IsValid())
                {
                    EgpuGlobalProfile = loadedEgpu;
                    EgpuGlobalProfile.Path = egpuProfilePath;
                    EgpuGlobalProfile.Cache = gameProfiles;
                }
                else
                {
                    Logger.Warn($"eGPU global profile at '{egpuProfilePath}' was invalid/unreadable; recreating defaults.");
                    EgpuGlobalProfile = CreateDefaultEgpuProfile(egpuProfilePath);
                    EgpuGlobalProfile.Save();
                }
            }

            Logger.Info("Create game profiles folder.");
            // Make sure game profiles folder is created.
            var gameProfilesFolder = GetGameProfilesFolder();
            if (!Directory.Exists(gameProfilesFolder))
            {
                Directory.CreateDirectory(gameProfilesFolder);
            }

            Logger.Info("Load game profiles.");
            // Read all existing game profiles.
            var xmlFiles = Directory.GetFiles(gameProfilesFolder, $"*{XML_EXTENSION}");
            foreach (string filePath in xmlFiles)
            {
                try
                {
                    var gameProfile = XmlHelper.FromXMLFile<GameProfile>(filePath);
                    if (!gameProfile.IsValid())
                    {
                        Logger.Warn($"Skipping invalid/unreadable game profile XML '{filePath}'.");
                        continue;
                    }
                    gameProfile.Path = filePath;
                    gameProfile.Cache = gameProfiles;
                    lock (GameProfile.ProfileLock)
                    {
                        gameProfiles[gameProfile.GameId] = gameProfile;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, $"Error reading or deserializing XML file '{filePath}': {ex.Message}");
                }
            }

            Logger.Info("Initialize game profile properties.");
            perGameProfile = new PerGameProfileProperty(null, this);
            currentProfile = new GameProfileProperty(GlobalProfile, this);
            deleteGameProfile = new DeleteGameProfileProperty(this);
            egpuConnected = new EgpuConnectedProperty(this);
            egpuProfileEnabled = new EgpuProfileEnabledProperty(this);
            egpuName = new EgpuNameProperty(this);
        }

        private GameProfile CreateDefaultEgpuProfile(string path)
        {
            // Seed from undocked Global defaults so first dock feels familiar, with AutoTDP off
            // (AutoTDP targets the handheld APU's wattage, which rarely makes sense when an eGPU
            // handles rendering). Populate before attaching Path/Cache to issue a single Save().
            var p = new GameProfile(
                GameProfile.EGPU_GLOBAL_PROFILE_NAME,
                GameProfile.EGPU_GLOBAL_PROFILE_NAME,
                true,
                GlobalProfile.TDP,
                GlobalProfile.CPUBoost,
                GlobalProfile.CPUEPP,
                GlobalProfile.MaxCPUState,
                GlobalProfile.MinCPUState,
                null,
                null);
            p.LegionPerformanceMode = GlobalProfile.LegionPerformanceMode ?? 3; // Performance default when docked
            p.TDPFast = GlobalProfile.TDPFast;
            p.TDPPeak = GlobalProfile.TDPPeak;
            p.AutoTDPEnabled = false;
            p.AutoTDPTargetFPS = GlobalProfile.AutoTDPTargetFPS;
            p.AutoTDPMinTDP = GlobalProfile.AutoTDPMinTDP;
            p.AutoTDPMaxTDP = GlobalProfile.AutoTDPMaxTDP;
            p.AutoTDPPauseWhenUnfocused = GlobalProfile.AutoTDPPauseWhenUnfocused;
            p.FPSLimit = GlobalProfile.FPSLimit;
            p.OSPowerMode = GlobalProfile.OSPowerMode;
            p.OverlayLevel = GlobalProfile.OverlayLevel;
            p.Path = path;
            p.Cache = gameProfiles;
            return p;
        }

        public static string GetEgpuGlobalProfilePath()
        {
            return Path.Combine(GetLocalFolderPath(), $"{GameProfile.EGPU_GLOBAL_PROFILE_NAME}{XML_EXTENSION}");
        }

        /// <summary>
        /// Runs one immediate eGPU detection probe (called at startup before profile restore).
        /// </summary>
        public void ProbeEgpuNow()
        {
            var (connected, name) = Systems.EgpuDetector.Probe();
            egpuDisconnectMisses = 0;
            if (connected)
            {
                Logger.Info($"eGPU detected on startup: '{name}'");
            }
            egpuName.SetValueSilent(connected ? name : string.Empty);
            egpuConnected.SetValueSilent(connected);
        }

        /// <summary>
        /// Runs an immediate eGPU probe (e.g., on wake from sleep/hibernate) and updates the
        /// eGPU properties right away without disconnect debounce. Returns true if connection
        /// state changed (so callers know OnEgpuOverrideStateChanged already re-applied profiles).
        /// </summary>
        public bool RefreshEgpuAfterResume()
        {
            var (connected, name) = Systems.EgpuDetector.Probe();
            egpuDisconnectMisses = 0;
            bool wasConnected = egpuConnected.Value;
            if (connected)
            {
                if (!string.Equals(egpuName.Value, name, StringComparison.Ordinal))
                {
                    egpuName.SetValue(name);
                }
                if (!wasConnected)
                {
                    Logger.Info($"eGPU detected on resume: '{name}'");
                    egpuConnected.SetValue(true);
                    return true;
                }
            }
            else if (wasConnected)
            {
                Logger.Info("eGPU no longer present on resume");
                egpuName.SetValue(string.Empty);
                egpuConnected.SetValue(false);
                return true;
            }
            return false;
        }

        public override void Update()
        {
            base.Update();

            if (++egpuPollTick % EgpuPollEveryTicks != 0)
                return;

            var (connected, name) = Systems.EgpuDetector.Probe();
            if (connected)
            {
                egpuDisconnectMisses = 0;
                if (!string.Equals(egpuName.Value, name, StringComparison.Ordinal))
                {
                    egpuName.SetValue(name);
                }
                if (!egpuConnected.Value)
                {
                    Logger.Info($"eGPU connected: '{name}'");
                    egpuConnected.SetValue(true);
                }
            }
            else if (egpuConnected.Value)
            {
                if (++egpuDisconnectMisses >= EgpuDisconnectDebounceMisses)
                {
                    egpuDisconnectMisses = 0;
                    Logger.Info("eGPU disconnected");
                    egpuName.SetValue(string.Empty);
                    egpuConnected.SetValue(false);
                }
            }
        }

        public void RefreshEgpuGlobalProfile()
        {
            try
            {
                var egpuProfilePath = GetEgpuGlobalProfilePath();
                GameProfile.FlushAllPendingWrites();
                if (File.Exists(egpuProfilePath))
                {
                    var fromDisk = XmlHelper.FromXMLFile<GameProfile>(egpuProfilePath);
                    if (fromDisk.IsValid())
                    {
                        fromDisk.Path = egpuProfilePath;
                        fromDisk.Cache = gameProfiles;
                        lock (GameProfile.ProfileLock)
                        {
                            gameProfiles[fromDisk.GameId] = fromDisk;
                        }
                        EgpuGlobalProfile = fromDisk;
                        Logger.Info($"Refreshed EgpuGlobalProfile from disk: mode={EgpuGlobalProfile.LegionPerformanceMode}, TDP={EgpuGlobalProfile.TDP}, AutoTDP={EgpuGlobalProfile.AutoTDPEnabled}");
                        return;
                    }
                    Logger.Warn($"RefreshEgpuGlobalProfile: disk copy at '{egpuProfilePath}' was unreadable/invalid, falling back to cache");
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"RefreshEgpuGlobalProfile: disk re-read failed, falling back to cache: {ex.Message}");
            }

            lock (GameProfile.ProfileLock)
            {
                if (gameProfiles.TryGetValue(EgpuGlobalProfile.GameId, out GameProfile cached) && cached.IsValid())
                {
                    EgpuGlobalProfile = cached;
                }
            }
        }

        public static string GetGameProfilesFolder()
        {
            return Path.Combine(GetLocalFolderPath(), PROFILE_FOLDER_NAME);
        }

        public static string GetGlobalProfilePath()
        {
            return Path.Combine(GetLocalFolderPath(), $"{GameProfile.GLOBAL_PROFILE_NAME}{XML_EXTENSION}");
        }

        /// <summary>
        /// Refreshes the GlobalProfile field from disk first, then from the in-memory
        /// cache. Disk re-read catches edits the widget made to global.xml that the
        /// helper's in-memory copy hasn't seen — without this, helper boots with a
        /// snapshot of the file and never re-reads, so user-edited lighting/perf
        /// values get reverted to the boot-time snapshot the next time the game
        /// stops and helper applies "global" (issue #79: "stick light always
        /// changes to dynamic, where I had it at pulse slow speed").
        ///
        /// Property change handlers (TDP_PropertyChanged, etc.) update CurrentProfile
        /// which is a struct copy. Save() writes to the cache/disk, but the
        /// GlobalProfile field stays stale. Call this before reading GlobalProfile
        /// to get the latest values.
        /// </summary>
        public void RefreshGlobalProfile()
        {
            // Re-read disk first. Widget edits to global.xml are otherwise invisible
            // to helper's in-memory cache because the two processes don't share state.
            // FlushPendingWrites first so any debounced helper-side save lands before
            // we read (else we'd read our own pre-write snapshot).
            try
            {
                var globalProfilePath = GetGlobalProfilePath();
                Shared.Data.GameProfile.FlushAllPendingWrites();
                if (File.Exists(globalProfilePath))
                {
                    var fromDisk = Shared.Utilities.XmlHelper.FromXMLFile<Shared.Data.GameProfile>(globalProfilePath);
                    if (fromDisk.IsValid())
                    {
                        fromDisk.Path = globalProfilePath;
                        fromDisk.Cache = gameProfiles;
                        lock (GameProfile.ProfileLock)
                        {
                            gameProfiles[fromDisk.GameId] = fromDisk;
                        }
                        GlobalProfile = fromDisk;
                        Logger.Info($"Refreshed GlobalProfile from disk: TDP={GlobalProfile.TDP}, CPUBoost={GlobalProfile.CPUBoost}, EPP={GlobalProfile.CPUEPP}, LightMode={GlobalProfile.LegionLightMode}, LightSpeed={GlobalProfile.LegionLightSpeed}");
                        return;
                    }
                    Logger.Warn($"RefreshGlobalProfile: disk copy at '{globalProfilePath}' was unreadable/invalid, falling back to cache");
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"RefreshGlobalProfile: disk re-read failed, falling back to cache: {ex.Message}");
            }

            // Fallback: use in-memory cache (matches prior behavior on read failure).
            lock (GameProfile.ProfileLock)
            {
                if (gameProfiles.TryGetValue(GlobalProfile.GameId, out GameProfile cached) && cached.IsValid())
                {
                    GlobalProfile = cached;
                    Logger.Info($"Refreshed GlobalProfile from cache: TDP={GlobalProfile.TDP}, CPUBoost={GlobalProfile.CPUBoost}, EPP={GlobalProfile.CPUEPP}");
                }
            }
        }

        public bool TryGetProfile(GameId gameId, out GameProfile gameProfile)
        {
            lock (GameProfile.ProfileLock)
            {
                // Fast path: exact match
                if (gameProfiles.TryGetValue(gameId, out gameProfile))
                {
                    return true;
                }

                // Fallback: try matching by path only (handles name variations like "Game Name" vs "Game: Name")
                if (!string.IsNullOrEmpty(gameId.Path))
                {
                    foreach (var kvp in gameProfiles)
                    {
                        if (string.Equals(kvp.Key.Path, gameId.Path, StringComparison.OrdinalIgnoreCase))
                        {
                            Logger.Debug($"Profile matched by path (name mismatch: '{gameId.Name}' vs '{kvp.Key.Name}'): {gameId.Path}");
                            gameProfile = kvp.Value;
                            return true;
                        }
                    }
                }

                // Fallback: try normalized name match (removes punctuation, case-insensitive)
                var normalizedName = NormalizeName(gameId.Name);
                foreach (var kvp in gameProfiles)
                {
                    if (NormalizeName(kvp.Key.Name) == normalizedName)
                    {
                        Logger.Debug($"Profile matched by normalized name: '{gameId.Name}' -> '{kvp.Key.Name}'");
                        gameProfile = kvp.Value;
                        return true;
                    }
                }
            }

            gameProfile = default;
            return false;
        }

        /// <summary>
        /// Normalizes a game name for fuzzy matching by removing punctuation and converting to lowercase.
        /// </summary>
        private static string NormalizeName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return string.Empty;

            // Remove common punctuation that varies between sources (colons, dashes, etc.)
            // and convert to lowercase for case-insensitive comparison
            var normalized = new System.Text.StringBuilder();
            foreach (var c in name.ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(c) || c == ' ')
                {
                    normalized.Append(c);
                }
            }
            return normalized.ToString().Trim();
        }

        private static string BuildUniqueProfilePath(GameId gameId)
        {
            string stem = Path.GetFileNameWithoutExtension(gameId.Path);
            if (string.IsNullOrWhiteSpace(stem)) stem = gameId.Name ?? "game";
            foreach (char bad in Path.GetInvalidFileNameChars())
                stem = stem.Replace(bad, '_');

            string folder = GetGameProfilesFolder();
            string candidate = Path.Combine(folder, $"{stem}{XML_EXTENSION}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }

            // Distinct games that share a generic exe name (e.g. Shipping.exe / game.exe):
            // disambiguate with a short stable hash of the full path/name so they don't overwrite each other.
            string key = (gameId.Path ?? gameId.Name ?? "").ToLowerInvariant();
            uint hash = 2166136261u;
            foreach (char c in key)
            {
                hash ^= c;
                hash *= 16777619u;
            }
            return Path.Combine(folder, $"{stem}_{hash:x8}{XML_EXTENSION}");
        }

        public GameProfile AddNewProfile(GameId gameId)
        {
            if (TryGetProfile(gameId, out var gameProfile))
            {
                Logger.Warn($"Already have profile for {gameId.Name}.");
                return gameProfile;
            }

            var newGameProfilePath = BuildUniqueProfilePath(gameId);
            // Populate all fields before attaching Path/Cache so we issue ONE Save() instead of 12.
            var newGameProfile = new GameProfile(gameId.Name, gameId.Path, true, CurrentProfile.TDP, CurrentProfile.CPUBoost, CurrentProfile.CPUEPP, CurrentProfile.MaxCPUState, CurrentProfile.MinCPUState, null, null);
            // Start from the current AutoTDP setup too. The constructor leaves it at the defaults
            // (off), so making a game profile while AutoTDP was running used to switch it off.
            newGameProfile.AutoTDPEnabled = CurrentProfile.AutoTDPEnabled;
            newGameProfile.AutoTDPTargetFPS = CurrentProfile.AutoTDPTargetFPS;
            newGameProfile.AutoTDPMinTDP = CurrentProfile.AutoTDPMinTDP;
            newGameProfile.AutoTDPMaxTDP = CurrentProfile.AutoTDPMaxTDP;
            newGameProfile.AutoTDPPauseWhenUnfocused = CurrentProfile.AutoTDPPauseWhenUnfocused;
            // And from the rest of what every profile stores since 1.9.7a: TDP mode, the Custom
            // SPPT / FPPT, FPS limit, Windows power mode and overlay.
            var current = CurrentProfile.Value;
            newGameProfile.LegionPerformanceMode = current.LegionPerformanceMode;
            newGameProfile.TDPFast = current.TDPFast;
            newGameProfile.TDPPeak = current.TDPPeak;
            newGameProfile.FPSLimit = current.FPSLimit;
            newGameProfile.OSPowerMode = current.OSPowerMode;
            newGameProfile.OverlayLevel = current.OverlayLevel;
            newGameProfile.Path = newGameProfilePath;
            newGameProfile.Cache = gameProfiles;
            newGameProfile.Save();
            Logger.Info($"Add new profile for {gameId.Name} at {newGameProfilePath}.");
            return newGameProfile;
        }

        /// <summary>
        /// Deletes a game profile by name.
        /// </summary>
        public bool DeleteProfile(string gameName)
        {
            if (string.IsNullOrEmpty(gameName))
            {
                return false;
            }

            string filePath;
            lock (GameProfile.ProfileLock)
            {
                // Find the profile by name
                GameId? targetKey = null;
                foreach (var kvp in gameProfiles)
                {
                    if (string.Equals(kvp.Key.Name, gameName, StringComparison.OrdinalIgnoreCase))
                    {
                        targetKey = kvp.Key;
                        break;
                    }
                }

                if (!targetKey.HasValue)
                {
                    Logger.Warn($"No profile found for {gameName} to delete");
                    return false;
                }

                var profile = gameProfiles[targetKey.Value];
                filePath = profile.Path;

                // Cancel any pending debounced save before removing/deleting so a queued timer
                // cannot resurrect the deleted XML file on disk.
                GameProfile.CancelPendingWrite(filePath);

                // Remove from dictionary
                gameProfiles.Remove(targetKey.Value);
            }

            // Delete the XML file
            if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath))
            {
                try
                {
                    File.Delete(filePath);
                    Logger.Info($"Deleted profile XML for {gameName} at {filePath}");
                }
                catch (Exception ex)
                {
                    Logger.Error($"Failed to delete profile XML for {gameName}: {ex.Message}");
                }
            }

            Logger.Info($"Deleted profile for {gameName}");
            return true;
        }

        /// <summary>
        /// Gets a profile by game path.
        /// </summary>
        public GameProfile? GetProfile(string gamePath)
        {
            if (string.IsNullOrEmpty(gamePath))
            {
                return null;
            }

            lock (GameProfile.ProfileLock)
            {
                foreach (var kvp in gameProfiles)
                {
                    if (string.Equals(kvp.Key.Path, gamePath, StringComparison.OrdinalIgnoreCase))
                    {
                        return kvp.Value;
                    }
                }
            }

            return null;
        }
    }
}
