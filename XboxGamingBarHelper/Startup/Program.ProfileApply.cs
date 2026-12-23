using Shared.Data;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;

namespace XboxGamingBarHelper
{
    // Since 1.9.7a the helper is the only owner of profiles. The widget keeps no copy: it shows
    // the live values the helper pushes, sends the user's changes as property sets (which the
    // handlers below record in the active profile), and reads the Profiles tab from ProfileList.
    //
    // Saved in every profile (Global and per game): TDP mode + Custom SPL / SPPT / FPPT, AutoTDP,
    // CPU Boost, EPP, min / max CPU state, FPS limit, Windows power mode, overlay on/off.
    // Controller, lighting and gyro settings stay device-wide (see ProfileSaveFlagsState).
    internal partial class Program
    {
        /// <summary>
        /// Applies a profile's performance settings to the device. Used by every profile switch
        /// (game start / exit, per-game profile on / off, startup). Must run inside
        /// isApplyingProfile = true, so the save handlers don't write the values straight back.
        /// </summary>
        /// <param name="defaultToCustom">For a per-game profile with no saved mode: switch to
        /// Custom (a new game profile starts there). The Global profile keeps the current mode.</param>
        // Base TDP (SPL) range of the Custom mode on the Legion Go 2 (the widget slider matches).
        private const int CustomTdpMinSplW = 5;
        private const int CustomTdpMaxSplW = 35;

        private static void ApplyPerformanceSettings(GameProfile profile, bool defaultToCustom)
        {
            string name = profile.GameId.Name;

            // TDP mode first: the Custom limits below only apply in Custom mode.
            int? mode = profile.LegionPerformanceMode;
            if (legionManager != null)
            {
                int target = mode.HasValue && mode.Value > 0 ? mode.Value : (defaultToCustom ? 255 : legionManager.LegionPerformanceMode.Value);
                if (legionManager.LegionPerformanceMode.Value != target)
                {
                    Logger.Info($"Profile '{name}': TDP mode {target} (was {legionManager.LegionPerformanceMode.Value})");
                    legionManager.LegionPerformanceMode.SetValue(target);
                }
            }

            // AutoTDP before TDP, so IsAutoTDPActive is cleared (or re-armed on AutoTDP's next
            // tick) before the profile's own TDP is written.
            ApplyAutoTDPSettings(
                profile.AutoTDPEnabled,
                profile.AutoTDPTargetFPS,
                profile.AutoTDPMinTDP,
                profile.AutoTDPMaxTDP,
                profile.AutoTDPPauseWhenUnfocused);

            performanceManager.TDP.SetProfileValue(profile.TDP);

            // Custom SPL / SPPT / FPPT, unless AutoTDP picks the wattage itself. SetCustomTDP
            // first (it flushes a pending switch to Custom, which the per-limit setters don't
            // wait for), then the three properties so the widget's sliders follow.
            if (legionManager != null && !profile.AutoTDPEnabled)
            {
                int spl = Math.Max(CustomTdpMinSplW, Math.Min(CustomTdpMaxSplW, profile.TDP));
                int sppt = Math.Max(spl, profile.TDPFast);
                int fppt = Math.Max(sppt, profile.TDPPeak);
                if (legionManager.LegionPerformanceMode.Value == 255)
                {
                    legionManager.SetCustomTDP(spl, sppt, fppt);
                    Logger.Info($"Profile '{name}': Custom limits {spl}/{sppt}/{fppt} W");
                }
                else
                {
                    // Another mode is active: keep the profile's Custom limits ready (nothing is
                    // written to the hardware), so switching to Custom later uses them instead of
                    // whatever the firmware reported at startup (1.9.8: Custom always began at 15 W).
                    legionManager.RememberCustomTDP(spl, sppt, fppt);
                    Logger.Info($"Profile '{name}': Custom limits {spl}/{sppt}/{fppt} W kept for when Custom is selected");
                }
                legionManager.LegionCustomTDPSlow.SetValue(spl);
                legionManager.LegionCustomTDPFast.SetValue(sppt);
                legionManager.LegionCustomTDPPeak.SetValue(fppt);
            }

            powerManager.CPUBoost.SetValue(profile.CPUBoost);
            powerManager.CPUEPP.SetValue(profile.CPUEPP);
            powerManager.MaxCPUState.SetValue(profile.MaxCPUState);
            powerManager.MinCPUState.SetValue(profile.MinCPUState);

            if (rtssManager?.FPSLimit != null)
            {
                rtssManager.FPSLimit.SetValue(Math.Max(0, profile.FPSLimit));
            }

            // Not recorded by profiles saved before 1.9.7a (and not migrated): leave as is.
            if (int.TryParse(profile.OSPowerMode, out int osMode) && osMode >= 0 && osMode <= 2)
            {
                powerManager.OSPowerMode.SetValue(osMode);
            }
            if (profile.OverlayLevel.HasValue && onScreenDisplay != null)
            {
                onScreenDisplay.SetValue(profile.OverlayLevel.Value > 0 ? 1 : 0);
            }

            Logger.Info($"Applied profile '{name}': mode={mode?.ToString() ?? "-"}, TDP={profile.TDP}/{profile.TDPFast}/{profile.TDPPeak}, " +
                        $"AutoTDP={profile.AutoTDPEnabled}, boost={profile.CPUBoost}, EPP={profile.CPUEPP}, " +
                        $"CPU={profile.MinCPUState}-{profile.MaxCPUState}%, FPS={profile.FPSLimit}, " +
                        $"power={profile.OSPowerMode ?? "-"}, overlay={profile.OverlayLevel?.ToString() ?? "-"}");
        }

        /// <summary>Subscribes the save handlers for the per-profile settings added in 1.9.7a.</summary>
        private static void SubscribeProfileSettingSaves()
        {
            if (legionManager != null)
            {
                legionManager.LegionCustomTDPSlow.PropertyChanged += ProfileSetting_PropertyChanged;
                legionManager.LegionCustomTDPFast.PropertyChanged += ProfileSetting_PropertyChanged;
                legionManager.LegionCustomTDPPeak.PropertyChanged += ProfileSetting_PropertyChanged;
            }
            if (rtssManager?.FPSLimit != null) rtssManager.FPSLimit.PropertyChanged += ProfileSetting_PropertyChanged;
            if (powerManager?.OSPowerMode != null) powerManager.OSPowerMode.PropertyChanged += ProfileSetting_PropertyChanged;
            if (onScreenDisplay != null) onScreenDisplay.PropertyChanged += ProfileSetting_PropertyChanged;
        }

        /// <summary>
        /// Records a change to one of these settings in the active profile (per-game when one is
        /// in use, else Global), same as TDP_PropertyChanged and friends.
        /// </summary>
        private static void ProfileSetting_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (isApplyingProfile || IsInProfileSwitchCooldown()) return;

            var profile = profileManager?.CurrentProfile;
            if (profile == null) return;

            try
            {
                if (legionManager != null && (ReferenceEquals(sender, legionManager.LegionCustomTDPSlow)
                    || ReferenceEquals(sender, legionManager.LegionCustomTDPFast) || ReferenceEquals(sender, legionManager.LegionCustomTDPPeak)))
                {
                    // AutoTDP owns the wattage while it runs; its limits are not the profile's.
                    if (performanceManager?.IsAutoTDPActive == true) return;
                    if (ReferenceEquals(sender, legionManager.LegionCustomTDPSlow)) profile.TDP = legionManager.LegionCustomTDPSlow.Value;
                    else if (ReferenceEquals(sender, legionManager.LegionCustomTDPFast)) profile.TDPFast = legionManager.LegionCustomTDPFast.Value;
                    else profile.TDPPeak = legionManager.LegionCustomTDPPeak.Value;
                }
                else if (ReferenceEquals(sender, rtssManager?.FPSLimit))
                {
                    profile.FPSLimit = Math.Max(0, rtssManager.FPSLimit.Value);
                }
                else if (ReferenceEquals(sender, powerManager?.OSPowerMode))
                {
                    profile.OSPowerMode = powerManager.OSPowerMode.Value;
                }
                else if (ReferenceEquals(sender, onScreenDisplay))
                {
                    profile.OverlayLevel = onScreenDisplay.Value > 0 ? 1 : 0;
                }
                else
                {
                    return;
                }
                KeepGlobalProfileInSync();
            }
            catch (Exception ex)
            {
                Logger.Warn($"ProfileSetting_PropertyChanged failed: {ex.Message}");
            }
        }

        /// <summary>
        /// CurrentProfile holds its own copy of the profile; when it is the Global or eGPU Global
        /// profile, keep the matching field on the same values so restores read the latest edits.
        /// </summary>
        private static void KeepGlobalProfileInSync()
        {
            if (profileManager.CurrentProfile.IsEgpuGlobalProfile)
            {
                profileManager.EgpuGlobalProfile = profileManager.CurrentProfile.Value;
            }
            else if (profileManager.CurrentProfile.IsGlobalProfile)
            {
                profileManager.GlobalProfile = profileManager.CurrentProfile.Value;
            }
        }

        // ---- Profiles tab --------------------------------------------------------------------

        /// <summary>
        /// The Profiles tab's data: the active profile, whether a per-game profile is in use,
        /// eGPU override state, and every profile's saved settings. Sent as JSON for "ProfileList".
        /// </summary>
        private static string BuildProfileListJson()
        {
            profileManager.RefreshGlobalProfile();
            profileManager.RefreshEgpuGlobalProfile();
            var current = profileManager.CurrentProfile.Value;

            // Snapshot under the cache lock: a profile save on another thread updates the cache.
            List<GameProfile> cached;
            lock (GameProfile.ProfileLock)
            {
                cached = profileManager.GameProfiles.Values.ToList();
            }

            var list = new List<Dictionary<string, object>>();
            list.Add(DescribeProfile(current.IsGlobalProfile ? current : profileManager.GlobalProfile, isGlobal: true, isEgpu: false));
            list.Add(DescribeProfile(current.IsEgpuGlobalProfile ? current : profileManager.EgpuGlobalProfile, isGlobal: true, isEgpu: true));
            foreach (var cachedProfile in cached)
            {
                var p = cachedProfile;
                if (p.IsAnyGlobalProfile) continue;
                // The live copy is newer than the cache's when it is the active profile.
                if (!current.IsAnyGlobalProfile && current.GameId.Equals(p.GameId)) p = current;
                list.Add(DescribeProfile(p, isGlobal: false, isEgpu: false));
            }

            var result = new Dictionary<string, object>
            {
                { "current", current.IsEgpuGlobalProfile ? "eGPU Global" : (current.IsGlobalProfile ? "" : current.GameId.Name ?? "") },
                { "perGame", profileManager.PerGameProfile.Value },
                { "runningGame", systemManager?.RunningGame?.Value.IsValid() == true ? systemManager.RunningGame.Value.GameId.Name ?? "" : "" },
                { "egpuConnected", profileManager.EgpuConnected.Value },
                { "egpuName", profileManager.EgpuName.Value ?? "" },
                { "egpuEnabled", profileManager.EgpuProfileEnabled.Value },
                { "egpuOverrideActive", profileManager.IsEgpuOverrideActive },
                { "profiles", list },
            };
            return System.Text.Json.JsonSerializer.Serialize(result);
        }

        private static Dictionary<string, object> DescribeProfile(GameProfile p, bool isGlobal, bool isEgpu = false)
        {
            return new Dictionary<string, object>
            {
                { "name", isEgpu ? "eGPU Global" : (isGlobal ? "Global" : p.GameId.Name ?? "") },
                { "path", isGlobal ? "" : p.GameId.Path ?? "" },
                { "global", isGlobal },
                { "egpu", isEgpu },
                { "use", isGlobal || p.Use },
                { "mode", p.LegionPerformanceMode ?? 0 },
                { "tdp", p.TDP },
                { "tdpFast", p.TDPFast },
                { "tdpPeak", p.TDPPeak },
                { "autoTdp", p.AutoTDPEnabled },
                { "autoTdpTarget", p.AutoTDPTargetFPS },
                { "autoTdpMin", p.AutoTDPMinTDP },
                { "autoTdpMax", p.AutoTDPMaxTDP },
                { "autoTdpPause", p.AutoTDPPauseWhenUnfocused },
                { "boost", p.CPUBoost },
                { "epp", p.CPUEPP },
                { "minState", p.MinCPUState },
                { "maxState", p.MaxCPUState },
                { "fps", p.FPSLimit },
                { "osPower", int.TryParse(p.OSPowerMode, out int os) ? os : -1 },
                { "overlay", p.OverlayLevel ?? -1 },
            };
        }

        private sealed class ProfileUpdateRequest
        {
            public string kind { get; set; } // "global" | "egpu" | "game"
            public string name { get; set; }
            public int? mode { get; set; }
            public bool? autoTdp { get; set; }
            public int? tdp { get; set; }
            public int? tdpFast { get; set; }
            public int? tdpPeak { get; set; }
            public int? autoTdpTarget { get; set; }
            public int? autoTdpMin { get; set; }
            public int? autoTdpMax { get; set; }
            public bool? autoTdpPause { get; set; }
            public bool? boost { get; set; }
            public int? epp { get; set; }
            public int? minState { get; set; }
            public int? maxState { get; set; }
            public int? fps { get; set; }
            public int? osPower { get; set; }
            public int? overlay { get; set; }
            public bool? use { get; set; }
        }

        /// <summary>
        /// Updates any profile (Global, eGPU Global, or a saved game profile) directly from the
        /// Profiles tab editor. When the edited profile is currently active, changes are both saved
        /// and applied live to hardware; when inactive, changes save straight to its XML without
        /// disturbing the current live settings.
        /// </summary>
        private static bool UpdateProfileFromWidget(string json)
        {
            if (string.IsNullOrWhiteSpace(json) || profileManager == null) return false;

            ProfileUpdateRequest req;
            try
            {
                req = System.Text.Json.JsonSerializer.Deserialize<ProfileUpdateRequest>(json);
            }
            catch (Exception ex)
            {
                Logger.Warn($"UpdateProfileFromWidget: bad JSON: {ex.Message}");
                return false;
            }
            if (req == null || string.IsNullOrWhiteSpace(req.kind)) return false;

            string kind = req.kind.Trim().ToLowerInvariant();

            lock (profileApplicationLock)
            {
                GameProfile target;
                bool isActive;
                bool isGlobalKind = kind == "global";
                bool isEgpuKind = kind == "egpu";

                if (isGlobalKind)
                {
                    profileManager.RefreshGlobalProfile();
                    isActive = profileManager.CurrentProfile.IsGlobalProfile;
                    target = isActive ? profileManager.CurrentProfile.Value : profileManager.GlobalProfile;
                }
                else if (isEgpuKind)
                {
                    profileManager.RefreshEgpuGlobalProfile();
                    isActive = profileManager.CurrentProfile.IsEgpuGlobalProfile;
                    target = isActive ? profileManager.CurrentProfile.Value : profileManager.EgpuGlobalProfile;
                }
                else if (kind == "game" && !string.IsNullOrWhiteSpace(req.name))
                {
                    GameProfile found = default;
                    bool exists = false;
                    lock (GameProfile.ProfileLock)
                    {
                        foreach (var kvp in profileManager.GameProfiles)
                        {
                            if (string.Equals(kvp.Key.Name, req.name, StringComparison.OrdinalIgnoreCase))
                            {
                                found = kvp.Value;
                                exists = true;
                                break;
                            }
                        }
                    }
                    if (!exists || !found.IsValid())
                    {
                        Logger.Warn($"UpdateProfileFromWidget: game profile '{req.name}' not found");
                        return false;
                    }
                    var current = profileManager.CurrentProfile.Value;
                    isActive = !current.IsAnyGlobalProfile && current.GameId.Equals(found.GameId);
                    target = isActive ? current : found;
                }
                else
                {
                    Logger.Warn($"UpdateProfileFromWidget: unsupported kind '{req.kind}'");
                    return false;
                }

                // Edit fields on a detached copy so we issue a single clean Save().
                string savedPath = target.Path;
                var savedCache = target.Cache;
                target.Path = null;
                target.Cache = null;

                if (req.mode.HasValue && (req.mode.Value == 1 || req.mode.Value == 2 || req.mode.Value == 3 || req.mode.Value == 255))
                    target.LegionPerformanceMode = req.mode.Value;

                if (req.autoTdp.HasValue)
                    target.AutoTDPEnabled = req.autoTdp.Value;

                if (req.tdp.HasValue)
                {
                    int spl = Math.Max(CustomTdpMinSplW, Math.Min(CustomTdpMaxSplW, req.tdp.Value));
                    target.TDP = spl;
                    if (target.TDPFast < spl) target.TDPFast = spl;
                    if (target.TDPPeak < target.TDPFast) target.TDPPeak = target.TDPFast;
                }
                if (req.tdpFast.HasValue)
                {
                    int sppt = Math.Max(target.TDP, Math.Min(CustomTdpMaxSplW, req.tdpFast.Value));
                    target.TDPFast = sppt;
                    if (target.TDPPeak < sppt) target.TDPPeak = sppt;
                }
                if (req.tdpPeak.HasValue)
                {
                    int fppt = Math.Max(target.TDPFast, Math.Min(CustomTdpMaxSplW, req.tdpPeak.Value));
                    target.TDPPeak = fppt;
                }

                if (req.autoTdpTarget.HasValue)
                    target.AutoTDPTargetFPS = Math.Max(30, Math.Min(144, req.autoTdpTarget.Value));
                if (req.autoTdpMin.HasValue)
                {
                    int minW = Math.Max(CustomTdpMinSplW, Math.Min(CustomTdpMaxSplW, req.autoTdpMin.Value));
                    target.AutoTDPMinTDP = minW;
                    if (target.AutoTDPMaxTDP < minW) target.AutoTDPMaxTDP = minW;
                }
                if (req.autoTdpMax.HasValue)
                {
                    int maxW = Math.Max(target.AutoTDPMinTDP, Math.Min(CustomTdpMaxSplW, req.autoTdpMax.Value));
                    target.AutoTDPMaxTDP = maxW;
                }
                if (req.autoTdpPause.HasValue)
                    target.AutoTDPPauseWhenUnfocused = req.autoTdpPause.Value;

                if (req.boost.HasValue)
                    target.CPUBoost = req.boost.Value;
                if (req.epp.HasValue)
                    target.CPUEPP = Math.Max(0, Math.Min(100, req.epp.Value));
                if (req.minState.HasValue)
                {
                    int minS = Math.Max(5, Math.Min(100, req.minState.Value));
                    target.MinCPUState = minS;
                    if (target.MaxCPUState < minS) target.MaxCPUState = minS;
                }
                if (req.maxState.HasValue)
                {
                    int maxS = Math.Max(target.MinCPUState, Math.Min(100, req.maxState.Value));
                    target.MaxCPUState = maxS;
                }
                if (req.fps.HasValue)
                    target.FPSLimit = Math.Max(0, req.fps.Value);
                if (req.osPower.HasValue)
                    target.OSPowerMode = (req.osPower.Value >= 0 && req.osPower.Value <= 2) ? req.osPower.Value.ToString() : null;
                if (req.overlay.HasValue)
                    target.OverlayLevel = req.overlay.Value < 0 ? (int?)null : (req.overlay.Value > 0 ? 1 : 0);

                bool useChanged = false;
                if (req.use.HasValue && !isGlobalKind && !isEgpuKind)
                {
                    useChanged = (target.Use != req.use.Value);
                    target.Use = req.use.Value;
                }

                target.Path = savedPath;
                target.Cache = savedCache;
                target.Save();

                if (isGlobalKind) profileManager.GlobalProfile = target;
                else if (isEgpuKind) profileManager.EgpuGlobalProfile = target;

                // Handle live application rules:
                // 1) Toggling `use` on the currently running game while undocked activates or deactivates it live.
                bool isRunningThisGame = !isGlobalKind && !isEgpuKind &&
                    systemManager?.RunningGame?.Value.IsValid() == true &&
                    !profileManager.IsEgpuOverrideActive &&
                    (systemManager.RunningGame.Value.GameId.Equals(target.GameId) ||
                     string.Equals(systemManager.RunningGame.Value.GameId.Name, target.GameId.Name, StringComparison.OrdinalIgnoreCase));

                if (useChanged && isRunningThisGame)
                {
                    isApplyingProfile = true;
                    try
                    {
                        if (target.Use)
                        {
                            Logger.Info($"UpdateProfile: enabling active game profile '{target.GameId.Name}' live");
                            profileManager.CurrentProfile.SetValueSilent(target);
                            profileManager.PerGameProfile.ForceSetValue(true);
                            ApplyPerformanceSettings(target, defaultToCustom: true);
                        }
                        else
                        {
                            Logger.Info($"UpdateProfile: disabling active game profile '{target.GameId.Name}' — restoring Global");
                            RestoreGlobalProfileSettings();
                        }
                    }
                    finally
                    {
                        profileSwitchTime = DateTime.UtcNow;
                        isApplyingProfile = false;
                    }
                    return true;
                }

                if (isActive)
                {
                    Logger.Info($"UpdateProfile: applying live edits to active profile '{target.GameId.Name}'");
                    isApplyingProfile = true;
                    try
                    {
                        profileManager.CurrentProfile.SetValueSilent(target);
                        KeepGlobalProfileInSync();
                        ApplyPerformanceSettings(target, defaultToCustom: !target.IsAnyGlobalProfile);
                    }
                    finally
                    {
                        profileSwitchTime = DateTime.UtcNow;
                        isApplyingProfile = false;
                    }
                }
                else
                {
                    Logger.Info($"UpdateProfile: saved offline edits to inactive profile '{target.GameId.Name}' (hardware unchanged)");
                }

                return true;
            }
        }

        // ---- One-time import of the widget's old profile copies -------------------------------

        private class WidgetProfileValues
        {
            public string name { get; set; }
            public int tdp { get; set; }
            public int tdpFast { get; set; }
            public int tdpPeak { get; set; }
            public int fps { get; set; }
            public int osPower { get; set; }
            public int overlay { get; set; }
        }

        /// <summary>
        /// Before 1.9.7a the widget kept its own copy of every profile, and some settings only
        /// lived there (FPS limit, Windows power mode, overlay, Custom SPPT / FPPT). The widget
        /// sends those once ("MigrateWidgetProfiles", a JSON array; name "Global" or the game
        /// name) and the helper writes them into its profiles. Unknown games are skipped.
        /// </summary>
        private static void MigrateWidgetProfiles(string json)
        {
            List<WidgetProfileValues> entries;
            try
            {
                entries = System.Text.Json.JsonSerializer.Deserialize<List<WidgetProfileValues>>(json);
            }
            catch (Exception ex)
            {
                Logger.Warn($"MigrateWidgetProfiles: bad payload: {ex.Message}");
                return;
            }
            if (entries == null) return;

            lock (profileApplicationLock)
            {
                profileManager.RefreshGlobalProfile();
                int migrated = 0;
                foreach (var entry in entries)
                {
                    if (string.IsNullOrWhiteSpace(entry?.name)) continue;

                    bool isGlobal = string.Equals(entry.name, "Global", StringComparison.OrdinalIgnoreCase);
                    GameProfile target;
                    if (isGlobal)
                    {
                        target = profileManager.GlobalProfile;
                    }
                    else
                    {
                        List<GameProfile> cached;
                        lock (GameProfile.ProfileLock) { cached = profileManager.GameProfiles.Values.ToList(); }
                        var match = cached.FirstOrDefault(p => !p.IsGlobalProfile
                            && string.Equals((p.GameId.Name ?? "").Trim(), entry.name.Trim(), StringComparison.OrdinalIgnoreCase));
                        if (match.GameId.Name == null)
                        {
                            Logger.Info($"MigrateWidgetProfiles: no helper profile for '{entry.name}', skipped");
                            continue;
                        }
                        target = match;
                    }

                    // The live copy is the newest one when this is the active profile.
                    bool isCurrent = profileManager.CurrentProfile.Value.GameId.Equals(target.GameId);
                    if (isCurrent) target = profileManager.CurrentProfile.Value;

                    if (entry.tdp > 0) target.TDP = entry.tdp;
                    if (entry.tdpFast > 0) target.TDPFast = entry.tdpFast;
                    if (entry.tdpPeak > 0) target.TDPPeak = entry.tdpPeak;
                    target.FPSLimit = Math.Max(0, entry.fps);
                    if (entry.osPower >= 0 && entry.osPower <= 2) target.OSPowerMode = entry.osPower.ToString();
                    target.OverlayLevel = entry.overlay > 0 ? 1 : 0;
                    // Each setter above saved the profile (and updated the shared cache).

                    if (isCurrent) profileManager.CurrentProfile.SetValueSilent(target);
                    if (isGlobal || target.IsGlobalProfile) profileManager.GlobalProfile = target;
                    migrated++;

                    // The helper applied this profile at startup, before these values existed
                    // (e.g. no FPS limit): apply it again now that it is complete.
                    if (isCurrent)
                    {
                        isApplyingProfile = true;
                        try { ApplyPerformanceSettings(target, defaultToCustom: !target.IsGlobalProfile); }
                        finally { isApplyingProfile = false; }
                    }
                }
                Logger.Info($"MigrateWidgetProfiles: migrated {migrated} of {entries.Count} profile(s)");
            }
        }
    }
}
