using NLog;
using Shared.Constants;
using Shared.Data;
using Shared.IPC;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.System;
using Windows.UI.Input.Preview.Injection;
using XboxGamingBarHelper.AMD;
using XboxGamingBarHelper.Core;
using XboxGamingBarHelper.Devices.Libraries.Legion;
using XboxGamingBarHelper.LosslessScaling;
using XboxGamingBarHelper.OnScreenDisplay;
using XboxGamingBarHelper.Performance;
using XboxGamingBarHelper.Power;
using XboxGamingBarHelper.Profile;
using XboxGamingBarHelper.RTSS;
using XboxGamingBarHelper.Settings;
using XboxGamingBarHelper.Systems;
using XboxGamingBarHelper.Labs;
using Shared.Enums;

namespace XboxGamingBarHelper
{
    internal partial class Program
    {
        // Where each setting is saved:
        // TDP, CPU Boost / EPP / state, FPS limit, Windows power mode and the overlay are always
        // saved in the active profile (1.9.7a: profiles store all of them, no widget checkboxes).
        // The controller / lighting / gyro flags below still come from the widget (all false).
        // - true  => setting is captured per-game; mid-session writes land in CurrentProfile.
        // - false => setting is global; mid-session writes land in GlobalProfile regardless of
        //            whether a game is active, so reboots don't pull stale per-game values back.
        private static class ProfileSaveFlagsState
        {
            public static bool TDP = true;
            public static bool CPUBoost = true;
            public static bool CPUEPP = true;
            public static bool CPUState = true;
            public static bool AMDFeatures = false;
            public static bool FPSLimit = true;
            public static bool OSPowerMode = true;
            public static bool HDR = false;
            public static bool Resolution = false;
            public static bool RefreshRate = false;
            public static bool OverlayLevel = true;
            public static bool CPUAffinity = false;
            public static bool NintendoLayout = false;
            public static bool Vibration = false;
            public static bool Lighting = false;
            public static bool ButtonMappings = false;
            public static bool GyroSettings = false;
        }

        internal static void ApplyProfileSaveFlags(string configJson)
        {
            try
            {
                var cfg = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, bool>>(configJson);
                if (cfg == null) return;
                if (cfg.TryGetValue("AMDFeatures", out var v5)) ProfileSaveFlagsState.AMDFeatures = v5;
                if (cfg.TryGetValue("HDR", out var v9)) ProfileSaveFlagsState.HDR = v9;
                if (cfg.TryGetValue("Resolution", out var v10)) ProfileSaveFlagsState.Resolution = v10;
                if (cfg.TryGetValue("RefreshRate", out var v11)) ProfileSaveFlagsState.RefreshRate = v11;
                if (cfg.TryGetValue("CPUAffinity", out var v14)) ProfileSaveFlagsState.CPUAffinity = v14;
                if (cfg.TryGetValue("NintendoLayout", out var v15)) ProfileSaveFlagsState.NintendoLayout = v15;
                if (cfg.TryGetValue("Vibration", out var v16)) ProfileSaveFlagsState.Vibration = v16;
                if (cfg.TryGetValue("Lighting", out var v17)) ProfileSaveFlagsState.Lighting = v17;
                if (cfg.TryGetValue("ButtonMappings", out var v18)) ProfileSaveFlagsState.ButtonMappings = v18;
                if (cfg.TryGetValue("GyroSettings", out var v19)) ProfileSaveFlagsState.GyroSettings = v19;
                Logger.Info("Applied ProfileSaveFlags from widget "
                    + $"(TDP={ProfileSaveFlagsState.TDP}, CPUBoost={ProfileSaveFlagsState.CPUBoost}, "
                    + $"CPUEPP={ProfileSaveFlagsState.CPUEPP}, CPUState={ProfileSaveFlagsState.CPUState}, "
                    + $"NintendoLayout={ProfileSaveFlagsState.NintendoLayout}, "
                    + $"Vibration={ProfileSaveFlagsState.Vibration}, Lighting={ProfileSaveFlagsState.Lighting}, "
                    + $"ButtonMappings={ProfileSaveFlagsState.ButtonMappings}, GyroSettings={ProfileSaveFlagsState.GyroSettings})");
            }
            catch (Exception ex)
            {
                Logger.Error($"ApplyProfileSaveFlags: {ex.Message}");
            }
        }

        // Routes a setting save to CurrentProfile (the active profile) when saveToProfile is true,
        // else to the Global profile (device-wide). The caller supplies the setter; the profile
        // setters handle the equality check and the debounced Save().
        private static void RouteProfileSave(bool saveToProfile, string settingName,
            Action<Profile.GameProfileProperty> edit)
        {
            if (saveToProfile)
            {
                Logger.Info($"Saving {settingName} to profile {profileManager.CurrentProfile.GameId.Name}");
                edit(profileManager.CurrentProfile);
                KeepGlobalProfileInSync();
            }
            else
            {
                Logger.Info($"Saving {settingName} to the Global profile (device-wide)");
                SaveToGlobalProfile(edit);
            }
        }

        /// <summary>
        /// Writes a device-wide setting into the Global profile. Profiles are value copies: when
        /// Global is the active profile, CurrentProfile holds its own copy, and editing only the
        /// GlobalProfile field let CurrentProfile's next save (e.g. a TDP change) overwrite the
        /// change with its stale copy. So the live copy is edited when Global is active, else a
        /// wrapper around the (refreshed) GlobalProfile, and both end up on the same values.
        /// </summary>
        private static void SaveToGlobalProfile(Action<Profile.GameProfileProperty> edit)
        {
            if (profileManager.CurrentProfile.IsGlobalProfile)
            {
                edit(profileManager.CurrentProfile);
                profileManager.GlobalProfile = profileManager.CurrentProfile.Value;
            }
            else
            {
                profileManager.RefreshGlobalProfile();
                var global = new Profile.GameProfileProperty(profileManager.GlobalProfile, profileManager);
                edit(global);
                profileManager.GlobalProfile = global.Value;
            }
        }

        /// <summary>
        /// Applies the controller settings (button remaps, gyro, deadzones, triggers, joystick
        /// mouse, vibration, lighting) at startup. They are device-wide since 1.9.7a: saved in
        /// the Global profile (see the ProfileSaveFlagsState controller flags) and no longer
        /// re-applied on game profile switches, where a game profile's empty controller fields
        /// used to reset the gyro to its defaults.
        /// </summary>
        private static void ApplyLegionControllerSettingsFromProfile()
        {
            profileManager.RefreshGlobalProfile();
            var profile = profileManager.GlobalProfile;
            var profileName = profile.GameId.Name;

            Logger.Info($"Applying Legion controller settings from profile: {profileName}");

            // Button mappings - skip empty/null fields (not configured in profile).
            // An explicit disabled mapping like {"Type":0,"GamepadAction":0,...} MUST be
            // applied so the hardware clear command is sent; otherwise buttons like Desktop
            // keep their hardware default (Xbox) even though the UI shows "Disabled".
            if (!string.IsNullOrEmpty(profile.LegionButtonY1))
            {
                Logger.Debug($"Applying LegionButtonY1: {profile.LegionButtonY1}");
                legionManager.LegionButtonY1.SetValue(profile.LegionButtonY1);
            }
            if (!string.IsNullOrEmpty(profile.LegionButtonY2))
            {
                Logger.Debug($"Applying LegionButtonY2: {profile.LegionButtonY2}");
                legionManager.LegionButtonY2.SetValue(profile.LegionButtonY2);
            }
            if (!string.IsNullOrEmpty(profile.LegionButtonY3))
            {
                Logger.Debug($"Applying LegionButtonY3: {profile.LegionButtonY3}");
                legionManager.LegionButtonY3.SetValue(profile.LegionButtonY3);
            }
            if (!string.IsNullOrEmpty(profile.LegionButtonM1))
            {
                Logger.Debug($"Applying LegionButtonM1: {profile.LegionButtonM1}");
                legionManager.LegionButtonM1.SetValue(profile.LegionButtonM1);
            }
            if (!string.IsNullOrEmpty(profile.LegionButtonM2))
            {
                Logger.Debug($"Applying LegionButtonM2: {profile.LegionButtonM2}");
                legionManager.LegionButtonM2.SetValue(profile.LegionButtonM2);
            }
            if (!string.IsNullOrEmpty(profile.LegionButtonM3))
            {
                Logger.Debug($"Applying LegionButtonM3: {profile.LegionButtonM3}");
                legionManager.LegionButtonM3.SetValue(profile.LegionButtonM3);
            }
            if (!string.IsNullOrEmpty(profile.LegionButtonDesktop))
            {
                Logger.Debug($"Applying LegionButtonDesktop: {profile.LegionButtonDesktop}");
                legionManager.LegionButtonDesktop.SetValue(profile.LegionButtonDesktop);
            }
            if (!string.IsNullOrEmpty(profile.LegionButtonPage))
            {
                Logger.Debug($"Applying LegionButtonPage: {profile.LegionButtonPage}");
                legionManager.LegionButtonPage.SetValue(profile.LegionButtonPage);
            }

            // Gyro settings
            // Apply explicit safe defaults when profile entries are missing so gyro never
            // inherits prior game/global values by accident.
            int legionGyroButton = profile.LegionGyroButton ?? 0;
            int legionGyroTarget = profile.LegionGyroTarget ?? 0;
            int legionGyroSensitivityX = profile.LegionGyroSensitivityX ?? 50;
            int legionGyroSensitivityY = profile.LegionGyroSensitivityY ?? 50;
            bool legionGyroInvertX = profile.LegionGyroInvertX ?? false;
            bool legionGyroInvertY = profile.LegionGyroInvertY ?? false;
            int legionGyroMappingType = profile.LegionGyroMappingType ?? 0;
            int legionGyroActivationMode = profile.LegionGyroActivationMode ?? 0;
            int legionGyroDeadzone = profile.LegionGyroDeadzone ?? 10;

            Logger.Debug($"Applying LegionGyroButton: {legionGyroButton}{(profile.LegionGyroButton.HasValue ? string.Empty : " (default)")}");
            legionManager.LegionGyroActivationButton.SetValue(legionGyroButton);

            Logger.Debug($"Applying LegionGyroTarget: {legionGyroTarget}{(profile.LegionGyroTarget.HasValue ? string.Empty : " (default)")}");
            legionManager.LegionGyroTarget.SetValue(legionGyroTarget);

            Logger.Debug($"Applying LegionGyroSensitivityX: {legionGyroSensitivityX}{(profile.LegionGyroSensitivityX.HasValue ? string.Empty : " (default)")}");
            legionManager.LegionGyroSensitivityX.SetValue(legionGyroSensitivityX);

            Logger.Debug($"Applying LegionGyroSensitivityY: {legionGyroSensitivityY}{(profile.LegionGyroSensitivityY.HasValue ? string.Empty : " (default)")}");
            legionManager.LegionGyroSensitivityY.SetValue(legionGyroSensitivityY);

            Logger.Debug($"Applying LegionGyroInvertX: {legionGyroInvertX}{(profile.LegionGyroInvertX.HasValue ? string.Empty : " (default)")}");
            legionManager.LegionGyroInvertX.SetValue(legionGyroInvertX);

            Logger.Debug($"Applying LegionGyroInvertY: {legionGyroInvertY}{(profile.LegionGyroInvertY.HasValue ? string.Empty : " (default)")}");
            legionManager.LegionGyroInvertY.SetValue(legionGyroInvertY);

            Logger.Debug($"Applying LegionGyroMappingType: {legionGyroMappingType}{(profile.LegionGyroMappingType.HasValue ? string.Empty : " (default)")}");
            legionManager.LegionGyroMappingType.SetValue(legionGyroMappingType);

            Logger.Debug($"Applying LegionGyroActivationMode: {legionGyroActivationMode}{(profile.LegionGyroActivationMode.HasValue ? string.Empty : " (default)")}");
            legionManager.LegionGyroActivationMode.SetValue(legionGyroActivationMode);

            Logger.Debug($"Applying LegionGyroDeadzone: {legionGyroDeadzone}{(profile.LegionGyroDeadzone.HasValue ? string.Empty : " (default)")}");
            legionManager.LegionGyroDeadzone.SetValue(legionGyroDeadzone);

            // Stick deadzones
            if (profile.LegionLeftStickDeadzone.HasValue)
            {
                Logger.Debug($"Applying LegionLeftStickDeadzone: {profile.LegionLeftStickDeadzone.Value}");
                legionManager.LegionLeftStickDeadzone.SetValue(profile.LegionLeftStickDeadzone.Value);
            }
            if (profile.LegionRightStickDeadzone.HasValue)
            {
                Logger.Debug($"Applying LegionRightStickDeadzone: {profile.LegionRightStickDeadzone.Value}");
                legionManager.LegionRightStickDeadzone.SetValue(profile.LegionRightStickDeadzone.Value);
            }

            // Trigger travel
            if (profile.LegionLeftTriggerStart.HasValue)
            {
                Logger.Debug($"Applying LegionLeftTriggerStart: {profile.LegionLeftTriggerStart.Value}");
                legionManager.LegionLeftTriggerStart.SetValue(profile.LegionLeftTriggerStart.Value);
            }
            if (profile.LegionLeftTriggerEnd.HasValue)
            {
                Logger.Debug($"Applying LegionLeftTriggerEnd: {profile.LegionLeftTriggerEnd.Value}");
                legionManager.LegionLeftTriggerEnd.SetValue(profile.LegionLeftTriggerEnd.Value);
            }
            if (profile.LegionRightTriggerStart.HasValue)
            {
                Logger.Debug($"Applying LegionRightTriggerStart: {profile.LegionRightTriggerStart.Value}");
                legionManager.LegionRightTriggerStart.SetValue(profile.LegionRightTriggerStart.Value);
            }
            if (profile.LegionRightTriggerEnd.HasValue)
            {
                Logger.Debug($"Applying LegionRightTriggerEnd: {profile.LegionRightTriggerEnd.Value}");
                legionManager.LegionRightTriggerEnd.SetValue(profile.LegionRightTriggerEnd.Value);
            }
            if (profile.LegionHairTriggers.HasValue)
            {
                Logger.Debug($"Applying LegionHairTriggers: {profile.LegionHairTriggers.Value}");
                legionManager.LegionHairTriggers.SetValue(profile.LegionHairTriggers.Value);
            }

            // Joystick as mouse was removed (1.9.7c): make sure neither stick is left acting as one.
            legionManager.DisableJoystickAsMouse();

            // Gamepad mapping
            if (!string.IsNullOrEmpty(profile.LegionGamepadMapping))
            {
                Logger.Debug($"Applying LegionGamepadMapping from profile");
                legionManager.LegionGamepadMapping.SetValue(profile.LegionGamepadMapping);
            }

            // Other controller settings. (The Nintendo Layout option was removed from the widget,
            // so a value saved in an old profile is no longer applied.)
            if (profile.LegionVibration.HasValue)
            {
                Logger.Debug($"Applying LegionVibration: {profile.LegionVibration.Value}");
                legionManager.LegionVibration.SetValue(profile.LegionVibration.Value);
            }
            if (profile.LegionVibrationMode.HasValue)
            {
                Logger.Debug($"Applying LegionVibrationMode: {profile.LegionVibrationMode.Value}");
                legionManager.LegionVibrationMode.SetValue(profile.LegionVibrationMode.Value);
            }

            // Lighting settings - apply color, brightness, and speed BEFORE mode
            // to prevent flash to white when mode is applied with old/default color
            if (!string.IsNullOrEmpty(profile.LegionLightColor))
            {
                Logger.Debug($"Applying LegionLightColor: {profile.LegionLightColor}");
                legionManager.LegionLightColor.SetValue(profile.LegionLightColor);
            }
            if (profile.LegionLightBrightness.HasValue)
            {
                Logger.Debug($"Applying LegionLightBrightness: {profile.LegionLightBrightness.Value}");
                legionManager.LegionLightBrightness.SetValue(profile.LegionLightBrightness.Value);
            }
            if (profile.LegionLightSpeed.HasValue)
            {
                Logger.Debug($"Applying LegionLightSpeed: {profile.LegionLightSpeed.Value}");
                legionManager.LegionLightSpeed.SetValue(profile.LegionLightSpeed.Value);
            }
            // Apply mode last so it uses the updated color/brightness/speed
            if (profile.LegionLightMode.HasValue)
            {
                Logger.Debug($"Applying LegionLightMode: {profile.LegionLightMode.Value}");
                legionManager.LegionLightMode.SetValue(profile.LegionLightMode.Value);
            }
            if (profile.LegionPowerLight.HasValue)
            {
                Logger.Debug($"Applying LegionPowerLight: {profile.LegionPowerLight.Value}");
                legionManager.LegionPowerLight.SetValue(profile.LegionPowerLight.Value);
            }
        }


        /// <summary>
        /// Applies a profile's AutoTDP settings. Clears IsAutoTDPActive first so the flat TDP
        /// value the caller applies right after isn't suppressed while AutoTDP is being turned off.
        /// Must be called within isApplyingProfile = true context (keeps the setter callbacks from
        /// writing these values back into whichever profile is current).
        /// </summary>
        private static void ApplyAutoTDPSettings(bool enabled, int targetFps, int minTdp, int maxTdp, bool pauseWhenUnfocused)
        {
            if (autoTDPManager == null) return;

            performanceManager.IsAutoTDPActive = false;
            autoTDPManager.Enabled.SetValue(enabled);
            autoTDPManager.TargetFPS.SetValue(targetFps);
            autoTDPManager.MinTDP.SetValue(minTdp);
            autoTDPManager.MaxTDP.SetValue(maxTdp);
            autoTDPManager.PauseWhenUnfocused.SetValue(pauseWhenUnfocused);
        }

        /// <summary>
        /// Restores global profile settings (TDP, AutoTDP, Legion mode, etc.)
        /// Called when transitioning away from a per-game profile:
        /// - Game stops (RunningGame becomes invalid)
        /// - Game changes from per-game profile game to non-per-game-profile game
        /// - Per-game profile is explicitly disabled by widget
        /// Must be called within isApplyingProfile = true context.
        /// </summary>
        private static void RestoreGlobalProfileSettings()
        {
            // Refresh GlobalProfile from cache — property change handlers (TDP_PropertyChanged, etc.)
            // update CurrentProfile (a struct copy), which saves to cache/disk, but the
            // GlobalProfile field stays stale since GameProfile is a struct.
            profileManager.RefreshGlobalProfile();

            // GameProfile.Equals compares only GameId, so SetValue skips updating when
            // CurrentProfile already has the Global GameId. Force-update the struct copy
            // silently (we apply all settings explicitly right below).
            profileManager.CurrentProfile.SetValueSilent(profileManager.GlobalProfile);

            ApplyPerformanceSettings(profileManager.GlobalProfile, defaultToCustom: false);
            profileManager.PerGameProfile.SetValue(false);
        }

        /// <summary>
        /// Activates the eGPU Global Profile (overriding undocked Global and all per-game profiles).
        /// Must be called within lock (profileApplicationLock) and isApplyingProfile = true.
        /// </summary>
        private static void RestoreEgpuGlobalProfileSettings()
        {
            profileManager.RefreshEgpuGlobalProfile();
            profileManager.CurrentProfile.SetValueSilent(profileManager.EgpuGlobalProfile);
            ApplyPerformanceSettings(profileManager.EgpuGlobalProfile, defaultToCustom: false);
            profileManager.PerGameProfile.ForceSetValue(false);
        }

        /// <summary>
        /// Handles eGPU hot-plug / hot-unplug or toggling the eGPU Global Profile override.
        /// Entering override switches straight to eGPU Global and pauses all game profiles;
        /// leaving override restores the running game's profile (if active) or undocked Global.
        /// </summary>
        private static void OnEgpuOverrideStateChanged(object sender, PropertyChangedEventArgs e)
        {
            if (profileManager == null) return;

            lock (profileApplicationLock)
            {
                if (isApplyingProfile)
                {
                    Logger.Debug("Skipping OnEgpuOverrideStateChanged - already applying profile");
                    return;
                }

                try
                {
                    isApplyingProfile = true;
                    GameProfile.FlushAllPendingWrites();

                    if (profileManager.IsEgpuOverrideActive)
                    {
                        if (!profileManager.CurrentProfile.IsEgpuGlobalProfile)
                        {
                            Logger.Info($"eGPU Global Profile override active ('{profileManager.EgpuName.Value}') — switching from '{profileManager.CurrentProfile.GameId.Name}' to eGPU Global");
                            RestoreEgpuGlobalProfileSettings();
                        }
                    }
                    else if (profileManager.CurrentProfile.IsEgpuGlobalProfile)
                    {
                        Logger.Info("eGPU Global Profile override ended — restoring undocked profile");
                        if (systemManager != null && systemManager.RunningGame.Value.IsValid()
                            && profileManager.TryGetProfile(systemManager.RunningGame.Value.GameId, out var runningGameProfile)
                            && runningGameProfile.Use)
                        {
                            Logger.Info($"Restoring active per-game profile for {systemManager.RunningGame.Value.GameId}");
                            profileManager.CurrentProfile.SetValueSilent(runningGameProfile);
                            profileManager.PerGameProfile.ForceSetValue(true);
                            ApplyPerformanceSettings(runningGameProfile, defaultToCustom: true);
                        }
                        else
                        {
                            RestoreGlobalProfileSettings();
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, $"OnEgpuOverrideStateChanged failed: {ex.Message}");
                }
                finally
                {
                    profileSwitchTime = DateTime.UtcNow;
                    isApplyingProfile = false;
                }
            }
        }

        private static void CurrentProfile_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            // Use lock to ensure atomic profile application and prevent interleaved settings
            // from rapid game switches (Game A → Game B → Game A)
            lock (profileApplicationLock)
            {
                // Prevent reentrant profile handling that can cause race conditions
                if (isApplyingProfile)
                {
                    Logger.Debug("Skipping CurrentProfile_PropertyChanged - already applying profile");
                    return;
                }

                if (profileManager.CurrentProfile.Use || profileManager.CurrentProfile.IsAnyGlobalProfile)
                {
                    try
                    {
                        isApplyingProfile = true;
                        Logger.Info($"Profile changed to {profileManager.CurrentProfile.GameId.Name}, apply it.");

                        // A per-game profile with no saved mode starts in Custom; Global keeps its mode.
                        ApplyPerformanceSettings(profileManager.CurrentProfile.Value, defaultToCustom: profileManager.CurrentProfile.Use);
                        profileManager.PerGameProfile.SetValue(profileManager.CurrentProfile.Use);
                    }
                    finally
                    {
                        profileSwitchTime = DateTime.UtcNow;
                        isApplyingProfile = false;
                    }
                }
                else
                {
                    Logger.Info($"Profile changed to {profileManager.CurrentProfile.GameId.Name} is not used.");
                }
            }
        }

        private static void PerGameProfile_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            lock (profileApplicationLock)
            {
                // Prevent reentrant profile handling
                if (isApplyingProfile)
                {
                    Logger.Debug("Skipping PerGameProfile_PropertyChanged - already applying profile");
                    return;
                }

                try
                {
                    isApplyingProfile = true;
                    if (profileManager.IsEgpuOverrideActive)
                    {
                        Logger.Info("Ignoring PerGameProfile toggle while eGPU Global Profile override is active");
                        if (!profileManager.CurrentProfile.IsEgpuGlobalProfile)
                        {
                            RestoreEgpuGlobalProfileSettings();
                        }
                        else if (profileManager.PerGameProfile.Value)
                        {
                            profileManager.PerGameProfile.ForceSetValue(false);
                        }
                        return;
                    }

                    GameProfile gameProfile;
                    if (profileManager.PerGameProfile)
                    {
                        // Don't enable per-game profile if there's no valid game running
                        // This prevents race conditions when game closes and stale PerGameProfile=true arrives
                        if (!systemManager.RunningGame.Value.IsValid())
                        {
                            Logger.Info("Ignoring PerGameProfile=true - no valid game running (stale message)");
                            return;
                        }

                        if (!profileManager.TryGetProfile(systemManager.RunningGame.Value.GameId, out gameProfile))
                        {
                            gameProfile = profileManager.AddNewProfile(systemManager.RunningGame.Value.GameId);
                        }
                        Logger.Info($"Enable per-game profile for {systemManager.RunningGame.Value.GameId}");
                        gameProfile.Use = true;

                        // Make it the current profile and apply its settings (CurrentProfile_PropertyChanged
                        // is blocked by isApplyingProfile). A new game profile with no saved mode starts in Custom.
                        profileManager.CurrentProfile.SetValueSilent(gameProfile);
                        ApplyPerformanceSettings(gameProfile, defaultToCustom: true);
                    }
                    else
                    {
                        // Don't disable per-game profile if a game with an active profile is still running
                        // This prevents race conditions when widget sends stale PerGameProfile=false
                        if (systemManager.RunningGame.Value.IsValid())
                        {
                            // Check if the current profile matches the running game (or a similar name variant)
                            var currentProfile = profileManager.CurrentProfile;
                            if (currentProfile != null && currentProfile != profileManager.GlobalProfile && currentProfile.Use)
                            {
                                var runningGameName = systemManager.RunningGame.Value.GameId.Name ?? "";
                                var profileName = currentProfile.GameId.Name ?? "";

                                // Check for exact match or name variants (e.g., "Game: Title" vs "Game Title")
                                bool isSameGame = string.Equals(runningGameName, profileName, StringComparison.OrdinalIgnoreCase) ||
                                                  runningGameName.Replace(":", "").Replace("  ", " ").Trim().Equals(
                                                      profileName.Replace(":", "").Replace("  ", " ").Trim(),
                                                      StringComparison.OrdinalIgnoreCase);

                                if (isSameGame)
                                {
                                    // Only ignore if this is likely a stale message from a recent game
                                    // transition (within 2 seconds). Otherwise, honor the user's explicit
                                    // toggle and restore global settings.
                                    double secondsSinceSwitch = (DateTime.UtcNow - profileSwitchTime).TotalSeconds;
                                    if (secondsSinceSwitch < 2)
                                    {
                                        Logger.Info($"Ignoring stale PerGameProfile=false - game '{runningGameName}' still running, recent switch {secondsSinceSwitch:F1}s ago");
                                        return;
                                    }
                                    Logger.Info($"Honoring PerGameProfile=false while game '{runningGameName}' is running (user toggle, {secondsSinceSwitch:F1}s since last switch)");
                                    // Fall through to disable per-game profile and restore global settings
                                }
                            }
                        }

                        if (profileManager.TryGetProfile(systemManager.RunningGame.Value.GameId, out gameProfile))
                        {
                            gameProfile.Use = false;
                        }
                        // Restore global profile and apply all its settings (TDP, AutoTDP, etc.)
                        // CurrentProfile_PropertyChanged is blocked by isApplyingProfile, so we
                        // must apply settings explicitly here
                        RestoreGlobalProfileSettings();
                    }
                }
                finally
                {
                    profileSwitchTime = DateTime.UtcNow;
                    isApplyingProfile = false;
                }
            }
        }

        private static void TDP_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            // Skip during profile application to prevent cross-contamination
            // (e.g., writing game profile TDP to global profile during switch)
            if (isApplyingProfile)
            {
                Logger.Debug($"Skipping TDP_PropertyChanged - already applying profile (TDP={performanceManager.TDP})");
                return;
            }

            // Skip stale widget messages during cooldown after profile switch
            if (IsInProfileSwitchCooldown())
            {
                Logger.Debug($"Skipping TDP_PropertyChanged - in profile switch cooldown (TDP={performanceManager.TDP})");
                return;
            }

            // TEST [ProfileSaveFlags-TDP]: With ProfileSaveTDP unchecked in the widget, change
            // TDP while a per-game profile is active. Expect the change to land in GlobalProfile
            // (and the per-game TDP to remain whatever was saved before). Pre-flag baseline:
            // always wrote to CurrentProfile regardless of flag.
            RouteProfileSave(ProfileSaveFlagsState.TDP, "TDP",
                cur => cur.TDP = performanceManager.TDP);
        }

        /// <summary>
        /// Saves AutoTDP setting changes to the active profile (per-game if one is in use, else
        /// global) — same pattern as <see cref="LegionControllerSetting_PropertyChanged"/>. No
        /// ProfileSaveFlags entry exists for AutoTDP; it always follows the active profile.
        /// </summary>
        private static void AutoTDPSetting_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (isApplyingProfile)
            {
                Logger.Debug("Skipping AutoTDPSetting_PropertyChanged - already applying profile");
                return;
            }

            if (IsInProfileSwitchCooldown())
            {
                Logger.Debug("Skipping AutoTDPSetting_PropertyChanged - in profile switch cooldown");
                return;
            }

            var profile = profileManager.CurrentProfile;

            if (ReferenceEquals(sender, autoTDPManager?.Enabled))
            {
                profile.AutoTDPEnabled = autoTDPManager.Enabled.Value;
                if (!autoTDPManager.Enabled.Value)
                {
                    ResetAutoTDPIdleTimer();
                }
            }
            else if (ReferenceEquals(sender, autoTDPManager?.TargetFPS))
            {
                profile.AutoTDPTargetFPS = autoTDPManager.TargetFPS.Value;
            }
            else if (ReferenceEquals(sender, autoTDPManager?.MinTDP))
            {
                profile.AutoTDPMinTDP = autoTDPManager.MinTDP.Value;
            }
            else if (ReferenceEquals(sender, autoTDPManager?.MaxTDP))
            {
                profile.AutoTDPMaxTDP = autoTDPManager.MaxTDP.Value;
            }
            else if (ReferenceEquals(sender, autoTDPManager?.PauseWhenUnfocused))
            {
                profile.AutoTDPPauseWhenUnfocused = autoTDPManager.PauseWhenUnfocused.Value;
            }
            else
            {
                return;
            }

            KeepGlobalProfileInSync();
        }

        private static void RunningGame_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            // #66: drive PresentMon subprocess lifecycle from the same RunningGame signal.
            // Wrap in try/catch in the caller so PresentMon faults never break profile flow.
            OnRunningGameChangedForPresentMon();

            lock (profileApplicationLock)
            {
                // Prevent reentrant profile handling
                if (isApplyingProfile)
                {
                    Logger.Debug("Skipping RunningGame_PropertyChanged - already applying profile");
                    return;
                }

                try
                {
                    isApplyingProfile = true;
                    if (profileManager.IsEgpuOverrideActive)
                    {
                        if (!profileManager.CurrentProfile.IsEgpuGlobalProfile)
                        {
                            Logger.Info("eGPU Global Profile override active — applying eGPU Global instead of game/undocked profile");
                            RestoreEgpuGlobalProfileSettings();
                        }
                        else
                        {
                            Logger.Info($"eGPU Global Profile override active — ignoring game change ({systemManager.RunningGame.GameId})");
                        }
                        return;
                    }

                    if (systemManager.RunningGame.Value.IsValid())
                    {
                        bool gameHasActiveProfile = false;
                        if (profileManager.TryGetProfile(systemManager.RunningGame.Value.GameId, out var runningGameProfile))
                        {
                            if (runningGameProfile.Use)
                            {
                                Logger.Info($"Game {systemManager.RunningGame.GameId} has per-game profile in use.");
                                profileManager.CurrentProfile.SetValueSilent(runningGameProfile);
                                gameHasActiveProfile = true;

                                // Notify widget that per-game profile is active.
                                // The widget may not auto-enable (e.g., disabled preference stored locally),
                                // so the helper must assert this to keep both sides in sync.
                                profileManager.PerGameProfile.ForceSetValue(true);

                                // Apply all settings explicitly. CurrentProfile_PropertyChanged is blocked
                                // by isApplyingProfile, so we must apply here (same as PerGameProfile_PropertyChanged).
                                ApplyPerformanceSettings(runningGameProfile, defaultToCustom: true);

                                Logger.Info($"Applied per-game profile settings for {systemManager.RunningGame.Value.GameId.Name}: TDP={runningGameProfile.TDP}");
                            }
                            else
                            {
                                Logger.Info($"Game {systemManager.RunningGame.GameId} has per-game profile but not in use.");
                            }
                        }
                        else
                        {
                            Logger.Info($"Game {systemManager.RunningGame.GameId} doesn't have per-game profile.");
                        }

                        // Only restore global if the current game doesn't have an active profile
                        // AND we're currently on a per-game profile from a previous game.
                        // Without the gameHasActiveProfile check, re-firing for the SAME game
                        // (e.g., foreground change) would incorrectly restore global and cause
                        // per-game AutoTDP settings to bleed into the global profile.
                        if (!gameHasActiveProfile && !profileManager.CurrentProfile.IsGlobalProfile)
                        {
                            Logger.Info($"Previous game had per-game profile active, restoring global profile for {systemManager.RunningGame.GameId}");
                            RestoreGlobalProfileSettings();
                        }
                    }
                    else
                    {
                        Logger.Info($"Stopped playing game, use global profile instead.");
                        RestoreGlobalProfileSettings();
                    }
                }
                finally
                {
                    profileSwitchTime = DateTime.UtcNow;
                    isApplyingProfile = false;
                }
            }
        }

    }
}
