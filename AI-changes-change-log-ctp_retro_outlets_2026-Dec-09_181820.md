# AI Change Log — ctp retro outlets

- **Date:** 2026-Dec-09 18:18:20
- **Repository:** `custom-google-home-retrofit-tools` (Beatrice / ctp retro outlets)
- **Summary:** Enabled `willReportState` support for all devices, implemented in-memory device status tracking for `QUERY` and `EXECUTE`, fixed Google Smart Home response/error bugs, and added an optional Google HomeGraph Report State client (`devices:reportStateAndNotification`).

---

## Changes Made

### 1. `src/Beatrice.Core/Configuration/DeviceDefinition.cs` (Modified)
- Added `public bool WillReportState { get; set; } = true;` so every configured device defaults to `willReportState: true` while still allowing per-device overrides in `appsettings.Beatrice.json`.

### 2. `src/Beatrice.Core/Device/DeviceInstance.cs` (Modified)
- Replaced hardcoded `WillReportState = false;` with `WillReportState = definition.WillReportState;` so each device instance reports its configured `willReportState` value in `action.devices.SYNC` and `action.devices.EXECUTE`.

### 3. `src/Beatrice.Core/Response/QueryActionResponse.cs` (Modified)
- Changed `QueryActionPayload.Devices` from `Dictionary<string, object>[]` to `Dictionary<string, Dictionary<string, object>>` so `action.devices.QUERY` returns a JSON object keyed by device ID (`{ "devices": { "<id>": { "online": true, "on": ... } } }`), matching the Google Smart Home schema.

### 4. `src/Beatrice.Core/Configuration/HomeGraphConfiguration.cs` (Created)
- Added `HomeGraphConfiguration` with `ServiceAccountKeyPath` to optionally point to a Google Cloud Service Account JSON key file for proactive HomeGraph Report State calls.

### 5. `src/Beatrice.Core/Service/HomeGraphReportStateService.cs` (Created)
- Added `IHomeGraphReportStateService` and `HomeGraphReportStateService`:
  - Authenticates with Google OAuth2 using an RS256-signed JWT built from the configured Service Account JSON key (using built-in .NET 7 `RSA.ImportFromPem` and `System.Text.Json`, requiring no extra NuGet packages).
  - Caches the OAuth2 access token safely across threads until 60 seconds before expiry.
  - Sends state updates to `https://homegraph.googleapis.com/v1/devices:reportStateAndNotification`.
  - Safely skips proactive calls (with an informational log) if `Beatrice:HomeGraph:ServiceAccountKeyPath` is empty or missing, and catches/logs network errors without failing `EXECUTE`.

### 6. `src/Beatrice.Core/Service/AutomationService.cs` (Modified)
- Added thread-safe in-memory state tracking (`ConcurrentDictionary<string, Dictionary<string, object>> _deviceStates`) initialized to `{ "online": true, "on": false }` for every configured device.
- Updated `DispatchAsync` to handle `action.devices.DISCONNECT`.
- Updated `ExecuteAsync`:
  - Updates `_deviceStates` from the executed `ActionCommand` (`OnOff`, `BrightnessAbsolute`, `ColorAbsolute`, `StartStop`, `PauseUnpause`, `SetToggles`, `ThermostatTemperatureSetPoint`, `ThermostatSetMode`, `Generic`).
  - Returns the actual resulting `States` on `SUCCESS` instead of hardcoded `"on": true`.
  - Fixed error responses to report failed device IDs (`errorIdsByCode[errorCode]`) instead of `successIds`, use valid Google Smart Home error codes (`"commandInsertFailed"` and `"deviceNotFound"`), and avoid a `NullReferenceException` when logging unknown device IDs.
  - Calls `IHomeGraphReportStateService.ReportStateAsync` after execution for all succeeded devices with `WillReportState == true`.
- Updated `GetStatesAsync` / `GetStateFromDeviceIdAsync` to return the tracked state dictionary keyed by device ID (and `"online": false, "status": "ERROR", "errorCode": "deviceNotFound"` for unknown device IDs).
- Logged `WillReportState` per device on startup.

### 7. `src/Beatrice.Core/Service/BeatriceServiceCollectionExtensions.cs` (Modified)
- Updated `AddBeatrice` to accept an optional `IConfiguration homeGraphConfiguration = null`, bind `HomeGraphConfiguration`, and register `IHomeGraphReportStateService` (`HomeGraphReportStateService`) as a singleton.

### 8. `src/Beatrice.Web/Startup.cs` (Modified)
- Passed `Configuration.GetSection("Beatrice:HomeGraph")` into `services.AddBeatrice(...)`.

### 9. `src/Beatrice.Web/appsettings.Beatrice.sample.json` (Modified)
- Added `"HomeGraph": { "ServiceAccountKeyPath": "" }` under `"Beatrice"`.
- Added `"WillReportState": true` to the sample device definitions.

---

## Deployment / Verification Notes

- `dotnet` SDK is not installed in the current macOS workspace environment, so please build and verify on your target host (e.g., Raspberry Pi / Linux) with:
  ```bash
  dotnet build src/Beatrice.sln
  ```
- To enable proactive HomeGraph Report State pushes, add the path to your Google Cloud Service Account JSON key in your `appsettings.Beatrice.json`:
  ```json
  "Beatrice": {
    "HomeGraph": {
      "ServiceAccountKeyPath": "/path/to/your-service-account-key.json"
    }
  }
  ```
  If left blank, `willReportState: true` and `QUERY`/`EXECUTE` status reporting still work normally and proactive HomeGraph HTTP calls are safely skipped.
