using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Windows.Data.Json;
using Windows.Foundation.Collections;
using Windows.Storage;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;

namespace XboxGamingBar
{
    // Profiles tab. The helper owns every profile (Global, eGPU Global, and per-game): it applies
    // them on game start / exit / eGPU dock and persists changes. Global Profile, eGPU Global
    // Profile, and Saved Game Profiles all share one consistent expandable dropdown card design
    // with inline gamepad-friendly controls (+/- steppers, dropdowns, toggles).
    //
    // Editing the currently active profile saves to XML and applies immediately to hardware;
    // editing any inactive profile saves directly to its XML without disturbing live settings.
    public sealed partial class GamingWidget
    {
        private sealed class HelperProfileEntry
        {
            public string Kind; // "global" | "egpu" | "game"
            public string Key;  // unique key for tracking expanded state
            public string Name;
            public string ExePath;
            public bool IsGlobal;
            public bool IsEgpu;
            public bool Use;
            public PerformanceProfile Values;
        }

        private List<HelperProfileEntry> helperProfiles = new List<HelperProfileEntry>();
        private bool helperEgpuConnected;
        private string helperEgpuName = "";
        private bool helperEgpuOverrideActive;
        private bool profileListRefreshQueued;
        private bool profileListRefreshPending;

        // Tracks which dropdown profile cards are currently expanded across re-renders.
        private readonly HashSet<string> _expandedProfileKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Tracks which multi-profile emulator groups are expanded.
        private readonly HashSet<string> _expandedGroupKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Monotonic edit counter so rapid +/- taps never snap back when an earlier pipe response returns.
        private int _profileEditGeneration;

        private static readonly int[] FpsPresetValues = { 0, 30, 40, 48, 60, 72, 90, 120, 144 };

        /// <summary>
        /// Refreshes the Profiles tab from the helper. Calls within a short window are coalesced
        /// into one request (game changes and toggles often arrive in bursts). If another refresh
        /// is requested while a request is already in flight, one follow-up pass runs immediately
        /// so post-delete / post-toggle updates are never dropped.
        /// </summary>
        private async void UpdateProfileDisplay()
        {
            if (profileListRefreshQueued)
            {
                profileListRefreshPending = true;
                return;
            }
            profileListRefreshQueued = true;
            int startGen = _profileEditGeneration;
            try
            {
                do
                {
                    profileListRefreshPending = false;
                    await Task.Delay(200);
                    if (isUnloading) return;
                    if (App.IsConnected)
                    {
                        string json = await RequestStringAsync(Shared.Enums.Function.ProfileList);
                        if (!string.IsNullOrEmpty(json) && _profileEditGeneration == startGen)
                        {
                            ParseProfileList(json);
                        }
                    }
                }
                while (profileListRefreshPending && !isUnloading);
            }
            catch (Exception ex)
            {
                Logger.Warn($"Profile list refresh failed: {ex.Message}");
            }
            finally
            {
                profileListRefreshQueued = false;
            }

            if (isUnloading || Dispatcher == null) return;
            if (_profileEditGeneration != startGen) return;
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                if (isUnloading) return;
                try { RenderProfilesTab(); }
                catch (Exception ex) { Logger.Warn($"Profiles tab render failed: {ex.Message}"); }
            });
        }

        private void ParseProfileList(string json)
        {
            var root = JsonObject.Parse(json);
            helperEgpuConnected = root.GetNamedBoolean("egpuConnected", false);
            helperEgpuName = root.GetNamedString("egpuName", "");
            helperEgpuOverrideActive = root.GetNamedBoolean("egpuOverrideActive", false);

            var list = new List<HelperProfileEntry>();
            foreach (var item in root.GetNamedArray("profiles", new JsonArray()))
            {
                if (item.ValueType != JsonValueType.Object) continue;
                var o = item.GetObject();
                bool isGlobal = o.GetNamedBoolean("global", false);
                bool isEgpu = o.GetNamedBoolean("egpu", false);
                string name = o.GetNamedString("name", "");
                int fps = (int)o.GetNamedNumber("fps", 0);
                int osPower = (int)o.GetNamedNumber("osPower", -1);
                int overlay = (int)o.GetNamedNumber("overlay", -1);
                string kind = isEgpu ? "egpu" : (isGlobal ? "global" : "game");
                string key = isEgpu ? "__egpu__" : (isGlobal ? "__global__" : $"game:{name}");

                list.Add(new HelperProfileEntry
                {
                    Kind = kind,
                    Key = key,
                    Name = isEgpu ? "eGPU Global Profile" : (isGlobal ? "Global Profile" : name),
                    ExePath = o.GetNamedString("path", ""),
                    IsGlobal = isGlobal,
                    IsEgpu = isEgpu,
                    Use = o.GetNamedBoolean("use", false),
                    Values = new PerformanceProfile
                    {
                        LegionPerformanceMode = (int)o.GetNamedNumber("mode", 2),
                        TDP = o.GetNamedNumber("tdp", 15),
                        TDPFast = o.GetNamedNumber("tdpFast", 17),
                        TDPPeak = o.GetNamedNumber("tdpPeak", 20),
                        AutoTDPEnabled = o.GetNamedBoolean("autoTdp", false),
                        AutoTDPTargetFPS = (int)o.GetNamedNumber("autoTdpTarget", 60),
                        AutoTDPMinTDP = (int)o.GetNamedNumber("autoTdpMin", 5),
                        AutoTDPMaxTDP = (int)o.GetNamedNumber("autoTdpMax", 35),
                        AutoTDPPauseWhenUnfocused = o.GetNamedBoolean("autoTdpPause", true),
                        CPUBoost = o.GetNamedBoolean("boost", false),
                        CPUEPP = o.GetNamedNumber("epp", 0),
                        MinCPUState = (int)o.GetNamedNumber("minState", 5),
                        MaxCPUState = (int)o.GetNamedNumber("maxState", 100),
                        FPSLimitEnabled = fps > 0,
                        FPSLimitValue = fps,
                        OSPowerMode = osPower,
                        OverlayLevel = overlay,
                    },
                });
            }
            helperProfiles = list;
        }

        private HelperProfileEntry FindHelperProfile(string gameName)
        {
            if (string.IsNullOrWhiteSpace(gameName)) return null;
            return helperProfiles.FirstOrDefault(p => !p.IsGlobal
                && string.Equals(p.Name?.Trim(), gameName.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        private bool IsEntryCurrentlyActive(HelperProfileEntry entry)
        {
            bool egpuActiveNow = IsEgpuOverrideActive || helperEgpuOverrideActive;
            if (entry.IsEgpu) return egpuActiveNow;
            if (egpuActiveNow) return false;

            bool perGameInUse = HasValidGame(currentGameName) && (PerGameProfileToggle?.IsOn ?? false);
            if (!entry.IsGlobal)
            {
                return perGameInUse && entry.Use &&
                    string.Equals(entry.Name?.Trim(), currentGameName?.Trim(), StringComparison.OrdinalIgnoreCase);
            }

            // Global profile is active whenever neither eGPU override nor a running game's profile is active.
            var activeGame = perGameInUse ? FindHelperProfile(currentGameName) : null;
            return activeGame == null || !activeGame.Use;
        }

        private void RenderProfilesTab()
        {
            if (GlobalProfilesContainer == null) return; // XAML not ready yet

            bool isLegion = legionGoDetected?.Value == true;
            bool egpuConnectedNow = (egpuConnected?.Value == true) || helperEgpuConnected;
            bool egpuActiveNow = IsEgpuOverrideActive || helperEgpuOverrideActive;
            string gpuLabel = !string.IsNullOrWhiteSpace(egpuName?.Value) ? egpuName.Value : helperEgpuName;

            var globalEntry = helperProfiles.FirstOrDefault(p => p.IsGlobal && !p.IsEgpu) ?? new HelperProfileEntry
            {
                Kind = "global",
                Key = "__global__",
                Name = "Global Profile",
                IsGlobal = true,
                IsEgpu = false,
                Use = true,
                Values = new PerformanceProfile()
            };
            var egpuEntry = helperProfiles.FirstOrDefault(p => p.IsEgpu) ?? new HelperProfileEntry
            {
                Kind = "egpu",
                Key = "__egpu__",
                Name = "eGPU Global Profile",
                IsGlobal = true,
                IsEgpu = true,
                Use = true,
                Values = new PerformanceProfile { LegionPerformanceMode = 3 }
            };

            GlobalProfilesContainer.Children.Clear();
            GlobalProfilesContainer.Children.Add(RenderProfileDropdownCard(
                globalEntry,
                isLegion,
                statusLine: null,
                secondaryBadge: egpuActiveNow ? "Paused" : null,
                egpuConnectedNow: egpuConnectedNow,
                egpuActiveNow: egpuActiveNow));

            string egpuStatusLine;
            if (egpuConnectedNow)
            {
                string namePart = string.IsNullOrWhiteSpace(gpuLabel) ? "eGPU" : gpuLabel;
                egpuStatusLine = egpuActiveNow
                    ? $"Docked · {namePart} (game profiles paused)"
                    : $"Connected · {namePart} (override off)";
            }
            else
            {
                egpuStatusLine = "No eGPU detected (connect via Thunderbolt/USB4)";
            }

            GlobalProfilesContainer.Children.Add(RenderProfileDropdownCard(
                egpuEntry,
                isLegion,
                statusLine: egpuStatusLine,
                secondaryBadge: egpuConnectedNow ? (egpuActiveNow ? null : "Override Off") : "Undocked",
                egpuConnectedNow: egpuConnectedNow,
                egpuActiveNow: egpuActiveNow));

            RenderSavedGameProfiles(isLegion, egpuActiveNow);
        }

        // ---- Saved game profiles list -----------------------------------------------------------

        private bool _profileSortModeRestored;

        private void RenderSavedGameProfiles(bool isLegion, bool egpuActiveNow)
        {
            if (AllGameProfilesContainer == null) return;

            if (!_profileSortModeRestored && ProfileSortComboBox != null)
            {
                _profileSortModeRestored = true;
                try
                {
                    if (ApplicationData.Current.LocalSettings.Values.TryGetValue("ProfileSortMode", out var modeObj) && modeObj is string saved)
                    {
                        foreach (var item in ProfileSortComboBox.Items)
                        {
                            if (item is ComboBoxItem cbi && (cbi.Tag as string) == saved && ProfileSortComboBox.SelectedItem != cbi)
                            {
                                ProfileSortComboBox.SelectedItem = cbi; // SelectionChanged re-renders
                                return;
                            }
                        }
                    }
                }
                catch (Exception ex) { Logger.Debug($"Restoring ProfileSortMode failed: {ex.Message}"); }
            }

            AllGameProfilesContainer.Children.Clear();

            var games = helperProfiles.Where(p => !p.IsGlobal).ToList();
            if (games.Count == 0)
            {
                AllGameProfilesContainer.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(255, 0x1C, 0x1F, 0x25)),
                    CornerRadius = new CornerRadius(14),
                    Padding = new Thickness(14),
                    Child = new TextBlock
                    {
                        Text = "No saved game profiles yet. Turn on 'Use a profile for this game' while a game is running to create one.",
                        FontSize = 12,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 0x9A, 0xA3, 0xAF)),
                        TextWrapping = TextWrapping.Wrap
                    }
                });
                return;
            }

            var groups = games
                .GroupBy(p => string.IsNullOrEmpty(p.ExePath) ? p.Name : Path.GetFileNameWithoutExtension(p.ExePath),
                         StringComparer.OrdinalIgnoreCase)
                .ToList();

            string sortMode = (ProfileSortComboBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "name";
            IEnumerable<IGrouping<string, HelperProfileEntry>> ordered = sortMode == "tdp"
                ? groups.OrderByDescending(g => g.Max(p => GetProfileTopTdp(p.Values)))
                : groups.OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

            foreach (var group in ordered)
            {
                var entries = group.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
                if (entries.Count == 1)
                {
                    // Single-profile game: render directly as one expandable editable card (no double-nesting).
                    var entry = entries[0];
                    string badge = !entry.Use
                        ? "Off"
                        : (egpuActiveNow && HasValidGame(currentGameName) &&
                           string.Equals(entry.Name?.Trim(), currentGameName?.Trim(), StringComparison.OrdinalIgnoreCase)
                           ? "Paused"
                           : null);
                    AllGameProfilesContainer.Children.Add(RenderProfileDropdownCard(
                        entry, isLegion, statusLine: null, secondaryBadge: badge,
                        egpuConnectedNow: false, egpuActiveNow: egpuActiveNow));
                }
                else
                {
                    // Multi-profile executable (e.g. emulator titles): group under one outer expander.
                    AllGameProfilesContainer.Children.Add(RenderProfileGroupExpander(group.Key, entries, isLegion, egpuActiveNow));
                }
            }
        }

        private void ProfileSortComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            try
            {
                var tag = (ProfileSortComboBox?.SelectedItem as ComboBoxItem)?.Tag as string;
                if (!string.IsNullOrEmpty(tag)) ApplicationData.Current.LocalSettings.Values["ProfileSortMode"] = tag;
                RenderSavedGameProfiles(legionGoDetected?.Value == true, IsEgpuOverrideActive || helperEgpuOverrideActive);
            }
            catch (Exception ex)
            {
                Logger.Debug($"ProfileSortComboBox_SelectionChanged failed: {ex.Message}");
            }
        }

        private int GetProfileTopTdp(PerformanceProfile p)
        {
            if (p.AutoTDPEnabled == true) return p.AutoTDPMaxTDP;
            if (legionGoDetected?.Value == true)
            {
                int modeIndex = Array.IndexOf(DefaultLegionModes, p.LegionPerformanceMode);
                if (modeIndex >= 0 && modeIndex < DefaultModeTdpValues.Length) return DefaultModeTdpValues[modeIndex];
            }
            return (int)p.TDP;
        }

        private Border RenderProfileGroupExpander(string groupName, List<HelperProfileEntry> entries, bool isLegion, bool egpuActiveNow)
        {
            var inner = new StackPanel { Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
            foreach (var entry in entries)
            {
                string badge = !entry.Use ? "Off" : null;
                inner.Children.Add(RenderProfileDropdownCard(
                    entry, isLegion, statusLine: null, secondaryBadge: badge,
                    egpuConnectedNow: false, egpuActiveNow: egpuActiveNow));
            }

            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            var icon = CreateGameIcon(entries.Select(p => p.ExePath).FirstOrDefault(p => !string.IsNullOrEmpty(p)), 0);
            if (icon != null) header.Children.Add(icon);
            header.Children.Add(new TextBlock
            {
                Text = groupName,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Colors.White),
                VerticalAlignment = VerticalAlignment.Center
            });
            header.Children.Add(CreatePill($"{entries.Count} profiles",
                Color.FromArgb(255, 0x26, 0x2A, 0x31),
                Color.FromArgb(255, 0xB9, 0xC0, 0xCC)));

            var exp = new Microsoft.UI.Xaml.Controls.Expander
            {
                Header = header,
                Content = inner,
                IsExpanded = _expandedGroupKeys.Contains(groupName),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            exp.Expanding += (s, a) => _expandedGroupKeys.Add(groupName);
            exp.Collapsed += (s, a) => _expandedGroupKeys.Remove(groupName);

            return new Border
            {
                Margin = new Thickness(0, 0, 0, 8),
                Child = exp
            };
        }

        // ---- Unified expandable, inline-editable profile card -----------------------------------

        private Border RenderProfileDropdownCard(
            HelperProfileEntry entry,
            bool isLegion,
            string statusLine,
            string secondaryBadge,
            bool egpuConnectedNow,
            bool egpuActiveNow)
        {
            bool isActive = IsEntryCurrentlyActive(entry);
            var accentColor = CurrentAccentColor;
            var p = entry.Values;

            // Live summary text inside the header — kept as a ref so inline edits update it immediately.
            var summaryText = new TextBlock
            {
                Text = BuildProfileSummaryText(p, isLegion),
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0x9A, 0xA3, 0xAF)),
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            // Header layout: [icon?] [title + badge + status/summary] [optional eGPU override toggle]
            var headerGrid = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            FrameworkElement iconEl = null;
            if (!entry.IsGlobal)
            {
                iconEl = CreateGameIcon(entry.ExePath, 10);
            }
            else
            {
                iconEl = new Border
                {
                    Width = 28,
                    Height = 28,
                    CornerRadius = new CornerRadius(8),
                    Margin = new Thickness(0, 0, 10, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = new SolidColorBrush(Color.FromArgb(255, 0x23, 0x27, 0x2E)),
                    Child = new FontIcon
                    {
                        Glyph = entry.IsEgpu ? "\uE945" : "\uE774", // Lightning / Globe (Segoe MDL2)
                        FontSize = 14,
                        Foreground = new SolidColorBrush(isActive ? accentColor : Color.FromArgb(255, 0xB9, 0xC0, 0xCC))
                    }
                };
            }
            if (iconEl != null)
            {
                Grid.SetColumn(iconEl, 0);
                headerGrid.Children.Add(iconEl);
            }

            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            titleRow.Children.Add(new TextBlock
            {
                Text = entry.Name,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Colors.White),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            });
            if (isActive)
            {
                titleRow.Children.Add(CreatePill("Active", accentColor, Color.FromArgb(255, 0x0A, 0x1A, 0x24)));
            }
            else if (!string.IsNullOrEmpty(secondaryBadge))
            {
                titleRow.Children.Add(CreatePill(secondaryBadge,
                    Color.FromArgb(255, 0x26, 0x2A, 0x31),
                    Color.FromArgb(255, 0x9A, 0xA3, 0xAF)));
            }

            var headerTextStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            headerTextStack.Children.Add(titleRow);
            if (!string.IsNullOrEmpty(statusLine))
            {
                headerTextStack.Children.Add(new TextBlock
                {
                    Text = statusLine,
                    FontSize = 11,
                    Foreground = new SolidColorBrush(egpuActiveNow ? accentColor : Color.FromArgb(255, 0xB9, 0xC0, 0xCC)),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
            }
            headerTextStack.Children.Add(summaryText);
            Grid.SetColumn(headerTextStack, 1);
            headerGrid.Children.Add(headerTextStack);

            // For eGPU Global Profile: keep the "Override when docked" toggle right in the header.
            if (entry.IsEgpu)
            {
                var overrideToggle = new ToggleSwitch
                {
                    IsOn = egpuProfileEnabled?.Value ?? true,
                    OnContent = "",
                    OffContent = "",
                    MinWidth = 0,
                    Margin = new Thickness(8, 0, 4, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                if (Resources.TryGetValue("ModernToggleStyle", out object toggleStyle) && toggleStyle is Style st)
                {
                    overrideToggle.Style = st;
                }
                overrideToggle.Toggled += (s, args) =>
                {
                    bool newVal = overrideToggle.IsOn;
                    if (egpuProfileEnabled != null && egpuProfileEnabled.Value != newVal)
                    {
                        egpuProfileEnabled.SetValue(newVal);
                    }
                };
                Grid.SetColumn(overrideToggle, 2);
                headerGrid.Children.Add(overrideToggle);
            }

            // Expandable editable body
            var body = BuildEditableProfileBody(entry, isLegion, isActive, summaryText);

            var expander = new Microsoft.UI.Xaml.Controls.Expander
            {
                Header = headerGrid,
                Content = body,
                IsExpanded = _expandedProfileKeys.Contains(entry.Key),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 6, 10, 10),
                Background = new SolidColorBrush(Color.FromArgb(255, 0x1C, 0x1F, 0x25)),
                BorderBrush = new SolidColorBrush(isActive
                    ? Color.FromArgb(180, accentColor.R, accentColor.G, accentColor.B)
                    : Color.FromArgb(30, 255, 255, 255)),
                BorderThickness = new Thickness(isActive ? 1.5 : 1),
                CornerRadius = new CornerRadius(14)
            };
            expander.Expanding += (s, a) => _expandedProfileKeys.Add(entry.Key);
            expander.Collapsed += (s, a) => _expandedProfileKeys.Remove(entry.Key);

            return new Border
            {
                Margin = new Thickness(0, 0, 0, 8),
                Child = expander
            };
        }

        private StackPanel BuildEditableProfileBody(
            HelperProfileEntry entry,
            bool isLegion,
            bool isActive,
            TextBlock summaryText)
        {
            var p = entry.Values;
            var root = new StackPanel { Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };

            var inset = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(255, 0x23, 0x27, 0x2E)),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 4, 12, 6)
            };
            var rows = new StackPanel();
            inset.Child = rows;
            root.Children.Add(inset);

            void RefreshSummary() => summaryText.Text = BuildProfileSummaryText(p, isLegion);

            // Contextual sub-panel for TDP limits (preset readout / Custom SPL-SPPT-FPPT / AutoTDP range)
            var tdpDetailsPanel = new StackPanel();

            void RebuildTdpDetails()
            {
                tdpDetailsPanel.Children.Clear();
                bool isAuto = p.AutoTDPEnabled == true;
                int effectiveMode = p.LegionPerformanceMode == 0 ? 2 : p.LegionPerformanceMode;

                if (isAuto)
                {
                    TextBlock minText = null;
                    TextBlock maxText = null;

                    tdpDetailsPanel.Children.Add(CreateStepperRow(
                        "Target FPS",
                        () => $"{p.AutoTDPTargetFPS} FPS",
                        delta =>
                        {
                            p.AutoTDPTargetFPS = ClampInt(p.AutoTDPTargetFPS + delta * 5, 30, 144);
                            RefreshSummary();
                            SendProfileUpdate(entry, new Dictionary<string, object> { { "autoTdpTarget", p.AutoTDPTargetFPS } });
                        },
                        out _));

                    tdpDetailsPanel.Children.Add(CreateStepperRow(
                        "AutoTDP Min",
                        () => $"{p.AutoTDPMinTDP} W",
                        delta =>
                        {
                            p.AutoTDPMinTDP = ClampInt(p.AutoTDPMinTDP + delta, 5, 35);
                            if (p.AutoTDPMaxTDP < p.AutoTDPMinTDP) p.AutoTDPMaxTDP = p.AutoTDPMinTDP;
                            if (maxText != null) maxText.Text = $"{p.AutoTDPMaxTDP} W";
                            RefreshSummary();
                            SendProfileUpdate(entry, new Dictionary<string, object>
                            {
                                { "autoTdpMin", p.AutoTDPMinTDP },
                                { "autoTdpMax", p.AutoTDPMaxTDP }
                            });
                        },
                        out minText));

                    tdpDetailsPanel.Children.Add(CreateStepperRow(
                        "AutoTDP Max",
                        () => $"{p.AutoTDPMaxTDP} W",
                        delta =>
                        {
                            p.AutoTDPMaxTDP = ClampInt(p.AutoTDPMaxTDP + delta, 5, 35);
                            if (p.AutoTDPMinTDP > p.AutoTDPMaxTDP) p.AutoTDPMinTDP = p.AutoTDPMaxTDP;
                            if (minText != null) minText.Text = $"{p.AutoTDPMinTDP} W";
                            RefreshSummary();
                            SendProfileUpdate(entry, new Dictionary<string, object>
                            {
                                { "autoTdpMin", p.AutoTDPMinTDP },
                                { "autoTdpMax", p.AutoTDPMaxTDP }
                            });
                        },
                        out maxText));

                    tdpDetailsPanel.Children.Add(CreateToggleRow(
                        "Pause unfocused",
                        p.AutoTDPPauseWhenUnfocused,
                        on =>
                        {
                            p.AutoTDPPauseWhenUnfocused = on;
                            SendProfileUpdate(entry, new Dictionary<string, object> { { "autoTdpPause", on } });
                        }));
                }
                else if (!isLegion || effectiveMode == 255)
                {
                    TextBlock splText = null;
                    TextBlock spptText = null;
                    TextBlock fpptText = null;

                    tdpDetailsPanel.Children.Add(CreateStepperRow(
                        isLegion ? "SPL (Sustained)" : "TDP",
                        () => $"{(int)Math.Round(p.TDP)} W",
                        delta =>
                        {
                            int spl = ClampInt((int)Math.Round(p.TDP) + delta, 5, 35);
                            p.TDP = spl;
                            if (p.TDPFast < spl) p.TDPFast = spl;
                            if (p.TDPPeak < p.TDPFast) p.TDPPeak = p.TDPFast;
                            if (spptText != null) spptText.Text = $"{(int)Math.Round(p.TDPFast)} W";
                            if (fpptText != null) fpptText.Text = $"{(int)Math.Round(p.TDPPeak)} W";
                            RefreshSummary();
                            SendProfileUpdate(entry, new Dictionary<string, object>
                            {
                                { "tdp", (int)Math.Round(p.TDP) },
                                { "tdpFast", (int)Math.Round(p.TDPFast) },
                                { "tdpPeak", (int)Math.Round(p.TDPPeak) }
                            });
                        },
                        out splText));

                    if (isLegion)
                    {
                        tdpDetailsPanel.Children.Add(CreateStepperRow(
                            "SPPT (Short Boost)",
                            () => $"{(int)Math.Round(p.TDPFast)} W",
                            delta =>
                            {
                                int sppt = ClampInt((int)Math.Round(p.TDPFast) + delta, (int)Math.Round(p.TDP), 35);
                                p.TDPFast = sppt;
                                if (p.TDPPeak < sppt) p.TDPPeak = sppt;
                                if (fpptText != null) fpptText.Text = $"{(int)Math.Round(p.TDPPeak)} W";
                                RefreshSummary();
                                SendProfileUpdate(entry, new Dictionary<string, object>
                                {
                                    { "tdpFast", (int)Math.Round(p.TDPFast) },
                                    { "tdpPeak", (int)Math.Round(p.TDPPeak) }
                                });
                            },
                            out spptText));

                        tdpDetailsPanel.Children.Add(CreateStepperRow(
                            "FPPT (Peak Boost)",
                            () => $"{(int)Math.Round(p.TDPPeak)} W",
                            delta =>
                            {
                                int fppt = ClampInt((int)Math.Round(p.TDPPeak) + delta, (int)Math.Round(p.TDPFast), 35);
                                p.TDPPeak = fppt;
                                RefreshSummary();
                                SendProfileUpdate(entry, new Dictionary<string, object> { { "tdpPeak", (int)Math.Round(p.TDPPeak) } });
                            },
                            out fpptText));
                    }
                }
                else
                {
                    int modeIdx = Array.IndexOf(DefaultLegionModes, effectiveMode);
                    string presetWatts = (modeIdx >= 0 && modeIdx < DefaultModeTdpValues.Length)
                        ? $"{DefaultModeTdpValues[modeIdx]} W (preset)"
                        : $"{(int)Math.Round(p.TDP)} W";
                    tdpDetailsPanel.Children.Add(CreateReadOnlyRow("Firmware TDP", presetWatts));
                }
            }

            // 1. TDP Mode dropdown
            var tdpModeOptions = isLegion
                ? new List<(int Tag, string Label)>
                {
                    (1, "Quiet (10W)"),
                    (2, "Balanced (15W)"),
                    (3, "Performance (20W)"),
                    (255, "Custom"),
                    (-1, "AutoTDP")
                }
                : new List<(int Tag, string Label)>
                {
                    (255, "Manual TDP"),
                    (-1, "AutoTDP")
                };

            int currentTdpModeTag = (p.AutoTDPEnabled == true)
                ? -1
                : (isLegion ? (p.LegionPerformanceMode == 0 ? 2 : p.LegionPerformanceMode) : 255);

            rows.Children.Add(CreateComboRow(
                "TDP Mode",
                tdpModeOptions,
                currentTdpModeTag,
                selectedTag =>
                {
                    if (selectedTag == -1)
                    {
                        p.AutoTDPEnabled = true;
                        RebuildTdpDetails();
                        RefreshSummary();
                        SendProfileUpdate(entry, new Dictionary<string, object> { { "autoTdp", true } });
                    }
                    else
                    {
                        p.AutoTDPEnabled = false;
                        if (isLegion) p.LegionPerformanceMode = selectedTag;
                        RebuildTdpDetails();
                        RefreshSummary();
                        var fields = new Dictionary<string, object> { { "autoTdp", false } };
                        if (isLegion) fields["mode"] = selectedTag;
                        SendProfileUpdate(entry, fields);
                    }
                }));

            // 2. Contextual TDP limits (preset / Custom SPL-SPPT-FPPT / AutoTDP range)
            RebuildTdpDetails();
            rows.Children.Add(tdpDetailsPanel);

            // 3. CPU Boost toggle
            rows.Children.Add(CreateToggleRow(
                "CPU Boost",
                p.CPUBoost,
                on =>
                {
                    p.CPUBoost = on;
                    RefreshSummary();
                    SendProfileUpdate(entry, new Dictionary<string, object> { { "boost", on } });
                }));

            // 4. CPU EPP stepper (0-100, step 5)
            rows.Children.Add(CreateStepperRow(
                "CPU EPP",
                () => $"{(int)Math.Round(p.CPUEPP)}",
                delta =>
                {
                    p.CPUEPP = ClampInt((int)Math.Round(p.CPUEPP) + delta * 5, 0, 100);
                    SendProfileUpdate(entry, new Dictionary<string, object> { { "epp", (int)Math.Round(p.CPUEPP) } });
                },
                out _));

            // 5. CPU Min / Max State steppers (5-100%, step 5)
            TextBlock minCpuText = null;
            TextBlock maxCpuText = null;
            rows.Children.Add(CreateStepperRow(
                "CPU Min State",
                () => $"{p.MinCPUState}%",
                delta =>
                {
                    p.MinCPUState = ClampInt(p.MinCPUState + delta * 5, 5, 100);
                    if (p.MaxCPUState < p.MinCPUState) p.MaxCPUState = p.MinCPUState;
                    if (maxCpuText != null) maxCpuText.Text = $"{p.MaxCPUState}%";
                    SendProfileUpdate(entry, new Dictionary<string, object>
                    {
                        { "minState", p.MinCPUState },
                        { "maxState", p.MaxCPUState }
                    });
                },
                out minCpuText));

            rows.Children.Add(CreateStepperRow(
                "CPU Max State",
                () => $"{p.MaxCPUState}%",
                delta =>
                {
                    p.MaxCPUState = ClampInt(p.MaxCPUState + delta * 5, 5, 100);
                    if (p.MinCPUState > p.MaxCPUState) p.MinCPUState = p.MaxCPUState;
                    if (minCpuText != null) minCpuText.Text = $"{p.MinCPUState}%";
                    SendProfileUpdate(entry, new Dictionary<string, object>
                    {
                        { "minState", p.MinCPUState },
                        { "maxState", p.MaxCPUState }
                    });
                },
                out maxCpuText));

            // 6. FPS Limit dropdown
            var fpsOptions = new List<(int Tag, string Label)>();
            int currentFps = p.FPSLimitEnabled && p.FPSLimitValue > 0 ? p.FPSLimitValue : 0;
            bool hasCurrentFps = false;
            foreach (int v in FpsPresetValues)
            {
                if (v == currentFps) hasCurrentFps = true;
                fpsOptions.Add((v, v == 0 ? "Off" : $"{v} FPS"));
            }
            if (!hasCurrentFps && currentFps > 0)
            {
                fpsOptions.Add((currentFps, $"{currentFps} FPS"));
                fpsOptions = fpsOptions.OrderBy(o => o.Tag).ToList();
            }

            rows.Children.Add(CreateComboRow(
                "FPS Limit",
                fpsOptions,
                currentFps,
                selectedFps =>
                {
                    p.FPSLimitEnabled = selectedFps > 0;
                    p.FPSLimitValue = selectedFps;
                    RefreshSummary();
                    SendProfileUpdate(entry, new Dictionary<string, object> { { "fps", selectedFps } });
                }));

            // 7. Power Mode dropdown
            var powerModeOptions = new List<(int Tag, string Label)>
            {
                (-1, "Unchanged"),
                (0, "Efficiency"),
                (1, "Balanced"),
                (2, "Performance")
            };
            int currentPowerMode = (p.OSPowerMode >= 0 && p.OSPowerMode <= 2) ? p.OSPowerMode : -1;
            rows.Children.Add(CreateComboRow(
                "Power Mode",
                powerModeOptions,
                currentPowerMode,
                selectedMode =>
                {
                    p.OSPowerMode = selectedMode;
                    SendProfileUpdate(entry, new Dictionary<string, object> { { "osPower", selectedMode } });
                }));

            // 8. Overlay dropdown
            var overlayOptions = new List<(int Tag, string Label)>
            {
                (-1, "Unchanged"),
                (0, "Off"),
                (1, "On")
            };
            int currentOverlay = p.OverlayLevel < 0 ? -1 : (p.OverlayLevel > 0 ? 1 : 0);
            rows.Children.Add(CreateComboRow(
                "Overlay",
                overlayOptions,
                currentOverlay,
                selectedOverlay =>
                {
                    p.OverlayLevel = selectedOverlay;
                    SendProfileUpdate(entry, new Dictionary<string, object> { { "overlay", selectedOverlay } });
                },
                showBottomSeparator: !entry.IsGlobal));

            // 9. Saved game profile controls: Enable toggle + Delete button
            if (!entry.IsGlobal)
            {
                rows.Children.Add(CreateToggleRow(
                    "Enable for this game",
                    entry.Use,
                    on =>
                    {
                        entry.Use = on;
                        SendProfileUpdate(entry, new Dictionary<string, object> { { "use", on } }, rerenderAfter: true);
                    },
                    showBottomSeparator: false));

                var footerGrid = new Grid { Margin = new Thickness(2, 2, 2, 0) };
                footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var hintText = new TextBlock
                {
                    Text = isActive ? "Active · edits apply live" : "Offline edit · saves for next launch",
                    FontSize = 11,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 0x9A, 0xA3, 0xAF)),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(hintText, 0);
                footerGrid.Children.Add(hintText);

                var deleteButton = new Button
                {
                    Content = "Delete",
                    FontSize = 12,
                    Height = 30,
                    Padding = new Thickness(12, 0, 12, 0),
                    CornerRadius = new CornerRadius(8),
                    Background = new SolidColorBrush(Color.FromArgb(70, 220, 50, 50)),
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 0xFF, 0x9E, 0x9E)),
                    BorderThickness = new Thickness(0),
                    Tag = entry.Name
                };
                deleteButton.Click += DeleteProfileButton_Click;
                Grid.SetColumn(deleteButton, 1);
                footerGrid.Children.Add(deleteButton);

                root.Children.Add(footerGrid);
            }
            else
            {
                root.Children.Add(new TextBlock
                {
                    Text = isActive
                        ? "Active · changes apply live & save automatically"
                        : (entry.IsEgpu
                            ? "Offline edit · applies automatically when eGPU docks"
                            : "Offline edit · applies when undocked / no game profile active"),
                    FontSize = 11,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 0x9A, 0xA3, 0xAF)),
                    Margin = new Thickness(2, 0, 2, 0),
                    TextWrapping = TextWrapping.Wrap
                });
            }

            return root;
        }

        // ---- Row builders (gamepad-friendly controls) -------------------------------------------

        private StackPanel CreateReadOnlyRow(string label, string value, bool showBottomSeparator = true)
        {
            var container = new StackPanel();
            var grid = new Grid { Margin = new Thickness(0, 7, 0, 7) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var lbl = new TextBlock
            {
                Text = label,
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0xB9, 0xC0, 0xCC)),
                VerticalAlignment = VerticalAlignment.Center
            };
            var val = new TextBlock
            {
                Text = value,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0x9A, 0xA3, 0xAF)),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(lbl, 0);
            Grid.SetColumn(val, 1);
            grid.Children.Add(lbl);
            grid.Children.Add(val);
            container.Children.Add(grid);

            if (showBottomSeparator)
                container.Children.Add(CreateRowSeparator());
            return container;
        }

        private StackPanel CreateStepperRow(
            string label,
            Func<string> getText,
            Action<int> onStep,
            out TextBlock valueTextBlock,
            bool showBottomSeparator = true)
        {
            var container = new StackPanel();
            var grid = new Grid { Margin = new Thickness(0, 5, 0, 5) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var lbl = new TextBlock
            {
                Text = label,
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0xB9, 0xC0, 0xCC)),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(lbl, 0);
            grid.Children.Add(lbl);

            var valueText = new TextBlock
            {
                Text = getText(),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Colors.White),
                MinWidth = 48,
                TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            valueTextBlock = valueText;

            var minusBtn = CreateStepperButton("−");
            minusBtn.Click += (s, e) =>
            {
                onStep(-1);
                valueText.Text = getText();
            };

            var plusBtn = CreateStepperButton("+");
            plusBtn.Click += (s, e) =>
            {
                onStep(1);
                valueText.Text = getText();
            };

            var controls = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center
            };
            controls.Children.Add(minusBtn);
            controls.Children.Add(valueText);
            controls.Children.Add(plusBtn);

            Grid.SetColumn(controls, 1);
            grid.Children.Add(controls);
            container.Children.Add(grid);

            if (showBottomSeparator)
                container.Children.Add(CreateRowSeparator());
            return container;
        }

        private static Button CreateStepperButton(string text)
        {
            return new Button
            {
                Content = text,
                FontSize = 15,
                FontWeight = FontWeights.Bold,
                Width = 32,
                Height = 30,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(Color.FromArgb(255, 0x2C, 0x31, 0x3A)),
                Foreground = new SolidColorBrush(Colors.White),
                BorderThickness = new Thickness(0),
                VerticalContentAlignment = VerticalAlignment.Center,
                HorizontalContentAlignment = HorizontalAlignment.Center
            };
        }

        private StackPanel CreateToggleRow(string label, bool initialValue, Action<bool> onChanged, bool showBottomSeparator = true)
        {
            var container = new StackPanel();
            var grid = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var lbl = new TextBlock
            {
                Text = label,
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0xB9, 0xC0, 0xCC)),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(lbl, 0);
            grid.Children.Add(lbl);

            var toggle = new ToggleSwitch
            {
                IsOn = initialValue,
                OnContent = "",
                OffContent = "",
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (Resources.TryGetValue("ModernToggleStyle", out object toggleStyle) && toggleStyle is Style st)
            {
                toggle.Style = st;
            }
            toggle.Toggled += (s, e) => onChanged(toggle.IsOn);

            Grid.SetColumn(toggle, 1);
            grid.Children.Add(toggle);
            container.Children.Add(grid);

            if (showBottomSeparator)
                container.Children.Add(CreateRowSeparator());
            return container;
        }

        private StackPanel CreateComboRow(
            string label,
            List<(int Tag, string Label)> options,
            int selectedTag,
            Action<int> onChanged,
            bool showBottomSeparator = true)
        {
            var container = new StackPanel();
            var grid = new Grid { Margin = new Thickness(0, 5, 0, 5) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var lbl = new TextBlock
            {
                Text = label,
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0xB9, 0xC0, 0xCC)),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(lbl, 0);
            grid.Children.Add(lbl);

            var combo = new ComboBox
            {
                MinWidth = 148,
                Height = 32,
                FontSize = 12,
                CornerRadius = new CornerRadius(8),
                VerticalAlignment = VerticalAlignment.Center
            };
            int selectIdx = 0;
            for (int i = 0; i < options.Count; i++)
            {
                combo.Items.Add(new ComboBoxItem { Content = options[i].Label, Tag = options[i].Tag });
                if (options[i].Tag == selectedTag) selectIdx = i;
            }
            combo.SelectedIndex = selectIdx;
            combo.SelectionChanged += (s, e) =>
            {
                if (combo.SelectedItem is ComboBoxItem cbi && cbi.Tag is int tag)
                {
                    onChanged(tag);
                }
            };

            Grid.SetColumn(combo, 1);
            grid.Children.Add(combo);
            container.Children.Add(grid);

            if (showBottomSeparator)
                container.Children.Add(CreateRowSeparator());
            return container;
        }

        private static Border CreateRowSeparator() =>
            new Border { Height = 1, Background = new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)) };

        private static Border CreatePill(string text, Color bg, Color fg) =>
            new Border
            {
                Background = new SolidColorBrush(bg),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(7, 1, 7, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = text,
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(fg)
                }
            };

        private static int ClampInt(int value, int min, int max) =>
            value < min ? min : (value > max ? max : value);

        // ---- Helper IPC: send inline profile edits ----------------------------------------------

        private async void SendProfileUpdate(
            HelperProfileEntry entry,
            Dictionary<string, object> fields,
            bool rerenderAfter = false)
        {
            int gen = ++_profileEditGeneration;
            try
            {
                if (!App.IsConnected)
                {
                    Logger.Warn("SendProfileUpdate skipped - helper not connected");
                    return;
                }

                var jsonObj = new JsonObject();
                jsonObj["kind"] = JsonValue.CreateStringValue(entry.Kind ?? "game");
                if (!entry.IsGlobal)
                {
                    jsonObj["name"] = JsonValue.CreateStringValue(entry.Name ?? "");
                }

                foreach (var kvp in fields)
                {
                    if (kvp.Value is bool b) jsonObj[kvp.Key] = JsonValue.CreateBooleanValue(b);
                    else if (kvp.Value is int i) jsonObj[kvp.Key] = JsonValue.CreateNumberValue(i);
                    else if (kvp.Value is double d) jsonObj[kvp.Key] = JsonValue.CreateNumberValue(d);
                    else if (kvp.Value is string s) jsonObj[kvp.Key] = JsonValue.CreateStringValue(s);
                }

                var req = new ValueSet();
                req.Add("UpdateProfile", jsonObj.Stringify());
                var response = await App.SendMessageAsync(req);

                if (isUnloading) return;
                if (response != null && response.TryGetValue("ProfileList", out object listObj) && listObj is string listJson && !string.IsNullOrEmpty(listJson))
                {
                    // Only overwrite local cache if no newer +/- tap happened while this call was in flight.
                    if (_profileEditGeneration == gen)
                    {
                        ParseProfileList(listJson);
                        if (rerenderAfter && Dispatcher != null)
                        {
                            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                            {
                                if (isUnloading) return;
                                RenderProfilesTab();
                                UpdateActiveProfileIndicator();
                            });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"SendProfileUpdate({entry.Name}) failed: {ex.Message}");
            }
        }

        // ---- Cached game icon helper ------------------------------------------------------------

        private Image CreateGameIcon(string exePath, double rightMargin)
        {
            if (string.IsNullOrEmpty(exePath)) return null;
            string iconPath = TryResolveCachedIconPath(exePath);
            if (string.IsNullOrEmpty(iconPath)) return null;
            return new Image
            {
                Width = 24,
                Height = 24,
                Margin = new Thickness(0, 0, rightMargin, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Source = new BitmapImage(new Uri(iconPath))
            };
        }

        private string TryResolveCachedIconPath(string exePath)
        {
            if (string.IsNullOrEmpty(exePath)) return null;
            try
            {
                string iconsFolder = Path.Combine(ApplicationData.Current.LocalCacheFolder.Path, "icons");
                if (!Directory.Exists(iconsFolder)) return null;

                string fileName;
                using (var md5 = System.Security.Cryptography.MD5.Create())
                {
                    var hash = md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes(exePath.ToLowerInvariant()));
                    var hashString = BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
                    var exeName = Path.GetFileNameWithoutExtension(exePath);
                    foreach (var c in Path.GetInvalidFileNameChars()) exeName = exeName.Replace(c, '_');
                    if (exeName.Length > 32) exeName = exeName.Substring(0, 32);
                    fileName = $"{exeName}_{hashString.Substring(0, 8)}.png";
                }
                string fullPath = Path.Combine(iconsFolder, fileName);
                return File.Exists(fullPath) ? fullPath : null;
            }
            catch (Exception ex)
            {
                Logger.Debug($"TryResolveCachedIconPath({exePath}) failed: {ex.Message}");
                return null;
            }
        }

        // ---- Deleting a game profile ------------------------------------------------------------

        private void DeleteProfileButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is string gameName)
            {
                Logger.Info($"Delete button clicked for game: {gameName}");
                DeleteGameProfile(gameName);
            }
        }

        private void DeleteGameProfile(string gameName)
        {
            var settings = ApplicationData.Current.LocalSettings;
            string controllerKey = $"ControllerProfile_Game_{gameName}";
            if (settings.Containers.ContainsKey(controllerKey))
            {
                settings.DeleteContainer(controllerKey);
                Logger.Info($"Deleted controller profile for {gameName}");
            }
            settings.Values.Remove($"ControllerProfileDisabled_{gameName}");

            if (string.Equals(gameName, currentGameName, StringComparison.OrdinalIgnoreCase) && PerGameProfileToggle?.IsOn == true)
            {
                PerGameProfileToggle.IsOn = false;
            }

            _expandedProfileKeys.Remove($"game:{gameName}");
            deleteGameProfile?.ForceSetValue(gameName);
            Logger.Info($"Sent DeleteGameProfile to helper for {gameName}");
            UpdateProfileDisplay();
        }

        // ---- Display helpers --------------------------------------------------------------------

        private string BuildProfileSummaryText(PerformanceProfile p, bool isLegion)
        {
            string tdpPart = p.AutoTDPEnabled == true
                ? $"AutoTDP {p.AutoTDPTargetFPS}fps ({p.AutoTDPMinTDP}-{p.AutoTDPMaxTDP}W)"
                : (isLegion
                    ? $"{GetProfileTDPModeName(p)} {GetProfileTDPText(p)}"
                    : $"{(int)Math.Round(p.TDP)}W");
            string boostPart = p.CPUBoost ? "Boost On" : "Boost Off";
            string fpsPart = p.FPSLimitEnabled && p.FPSLimitValue > 0 ? $"{p.FPSLimitValue} FPS" : "FPS Off";
            return $"{tdpPart} · {boostPart} · {fpsPart}";
        }

        private static string GetLegionModeShortName(int mode)
        {
            switch (mode)
            {
                case 1: return "Quiet";
                case 2: return "Balanced";
                case 3: return "Performance";
                case 255: return "Custom";
                default: return "Balanced";
            }
        }

        private string GetProfileTDPModeName(PerformanceProfile profile) => GetLegionModeShortName(profile.LegionPerformanceMode);

        private string GetProfileTDPText(PerformanceProfile profile)
        {
            if (profile.AutoTDPEnabled == true) return $"Auto {profile.AutoTDPTargetFPS} FPS";
            if (legionGoDetected?.Value == true)
            {
                int effectiveMode = profile.LegionPerformanceMode == 0 ? 2 : profile.LegionPerformanceMode;
                int modeIndex = Array.IndexOf(DefaultLegionModes, effectiveMode);
                if (modeIndex >= 0 && modeIndex < DefaultModeTdpValues.Length) return $"{DefaultModeTdpValues[modeIndex]}W";
                if (effectiveMode == 255) return $"{(int)Math.Round(profile.TDP)}/{(int)Math.Round(profile.TDPFast)}/{(int)Math.Round(profile.TDPPeak)}W";
            }
            return $"{(int)Math.Round(profile.TDP)}W";
        }
    }
}
