# GoTweaks unit tests

Unit tests for the **hardware-independent logic** in `Shared` and `XboxGamingBarHelper` — pure
logic that needs no Game Bar, handheld, or AMD/Legion hardware to exercise. This is the safety net
that lets fragile protocol, controller, AutoTDP, power, driver-check, and eGPU-detection logic be
changed and verified on any dev box (and in CI) instead of only on a handheld.

## Running

```
dotnet run --project Tests/Shared.Tests
```

(or build and run the produced `Shared.Tests.exe`). Uses **xUnit v3** in Microsoft Testing Platform
mode — the test project is a self-contained executable, so no `Microsoft.NET.Test.Sdk` / VSTest is
required. Exit code is non-zero if any test fails.

The test project is **intentionally not part of `XboxGamingBar.sln`** so it doesn't disturb the
production MSIX build or an open Visual Studio instance.

## What's covered

| File | Subject | Why it matters |
|------|---------|----------------|
| `PipeMessageTests.cs` | `Shared.IPC.PipeMessage` ToJson/FromJson round-trip, nested JSON payloads (`BatchData`), `RequestId` deduplication, invariant-culture numbers, escaping, malformed input | Single-pass JSON wire layer for **all** widget↔helper IPC |
| `PropertyUpdateArbiterTests.cs` | `Shared.Data.PropertyUpdateArbiter` timestamp conflict resolution & zero-timestamp stale-snapshot rejection (Issue #79) | Core widget↔helper sync arbitration decoupled from WinRT `ValueSet` |
| `LegionControllerModesTests.cs` | `Shared.Data.LegionControllerModes` USB product-ID / VID:PID → X-Input / D-Input / Dual D-Input / FPS | Controller Mode switch trusts this mapping to report real hardware state |
| `GyroSpikeFilterTests.cs` | `Shared.Data.GyroSpikeFilter` spike clamping / smoothing | Protects gyro streams from IMU glitch spikes |
| `LegionImuByteOrderTests.cs` | `Shared.Data.LegionImuByteOrder` raw HID IMU decoding | Ensures Legion Go 2 IMU axes decode correctly |
| `GameIdTests.cs` | `Shared.Data.GameId`, `RunningGame`, `TrackedGame` equality and hash-code edge cases | Prevents null-path equality bugs and `GetHashCode` crashes |
| `AutoTDPDescentGovernorTests.cs` | `AutoTDPDescentGovernor` steady wait, low-wattage `clearlyAbove` descent, slack drop, busy-GPU hold, hitch deferral, blame/floor backoff | Prevents AutoTDP stalls and stuttering regressions |
| `EgpuDetectorTests.cs` | `EgpuDetector.ClassifyAdapters` for NVIDIA, Intel Arc, dual-AMD RX, disabled-iGPU single-AMD RX, virtual/ghost adapter filtering | Ensures reliable eGPU Global Profile switching across all eGPU vendors |
| `EnergyMeterReaderTests.cs` | `EnergyMeterReader.ConvertRawMilliwattsToWatts` mW→W conversion and range guards | Prevents 1000× `<500 mW` idle spikes in OSD and AutoTDP |
| `UrlAllowlistTests.cs` | `LenovoDriverCheckService.IsTrustedLenovoHost` and `GoTweaksUpdateService.IsTrustedGitHubHost` | Locks down elevated download host allowlists against lookalike domains |

## Project layout / build notes

- **TFM `net10.0-windows10.0.26100.0`** — `Shared` references `Windows.winmd` for `ValueSet`, so
  the test project targets the matching Windows TFM.
- **`strip-winmd-deps.ps1` + the `StripWinmd*` targets** — strips `Windows.winmd` from the output
  and generated `deps.json` so CoreCLR starts cleanly in a non-packaged test host.
