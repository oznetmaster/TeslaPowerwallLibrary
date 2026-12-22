# Changelog

All notable changes are documented here. This project follows [Semantic Versioning](https://semver.org/).

This changelog records shipped features, fixes, compatibility and runtime dependency changes. See [development and validation history](DEVELOPMENT-HISTORY.md) for tests, CI, build tooling and work not yet released.

## [2.6.1](https://github.com/oznetmaster/TeslaPowerwallLibrary/releases/tag/v2.6.1) — 2026-12-22

- When a gateway reports `esCan.bus` as null, request equivalent MSA component signals through the June 2024 query variables. Restore available battery, solar and grid measurements while retaining unknown or ambiguous values as null. Retry a failed supplemental query after five minutes and retain the successful standard response.
- Accept boolean `ISLAND_GridConnected` values and normalize them to the existing grid-state names. June 2026 vendor-signed query captures remain intact.
- Update YamlDotNet to 18.1.2 to address [CVE-2026-142212](https://github.com/advisories/GHSA-r5w3-c3gf-w53h).

See the [release notes](RELEASE-NOTES.md).

## [2.6.0](https://github.com/oznetmaster/TeslaPowerwallLibrary/releases/tag/v2.6.0) — 2026-12-14

- Read Wi-Fi, Ethernet and cellular diagnostics and list the gateway's authorized clients through local TEDAPI.
- Revoke a client by its full fingerprint over signed LAN with `AllowLocalControl`. Removal resolves the key against a fresh gateway list and protects the current signing key by default.
- Update System.Text.Json to 10.0.16 in the library and login helper.

See the [release notes](RELEASE-NOTES.md).

## [2.5.2](https://github.com/oznetmaster/TeslaPowerwallLibrary/releases/tag/v2.5.2) — 2026-11-22

- Preserve the working TEDAPI session when a reconnect fails transiently. Explicit authentication rejection or a confirmed gateway identity mismatch still clears the session and its cached readings.
- Share concurrent FleetAPI cache-miss reads and honor HTTP `Retry-After` across Fleet reads. Forced reads remain separate and respect the cooldown.
- Fall back to the native customer status endpoint when sync-board uptime is unavailable.
- Include the nullable `MeterAggregates.Generator` reading when a generator meter is available. Detailed TEDAPI aggregates require a configured generator meter and preserve reported zeroes and missing values.
- Publish matching portable PDBs in a separate symbol package on GitHub and NuGet.

Assembly identity remains `2.0.0.0`. See the [release notes](RELEASE-NOTES.md).

## [2.5.1](https://github.com/oznetmaster/TeslaPowerwallLibrary/releases/tag/v2.5.1) — 2026-11-09

- Coordinate overlapping Owner/Fleet refreshes and delayed authentication failures so callers share one completed token rotation. Retain newly rotated credentials when an individual caller cancels and keep token notifications ordered.
- Support overlapping reads while sequencing authentication, site changes, controls and reconnects. Prevent older responses from replacing newer cached observations and invalidate caches after writes/site changes.
- Cancel admitted operations on disposal, reject new calls, prevent late state publication and defer owned transport/semaphore cleanup until admitted calls drain. Classic and TEDAPI transports retain their existing request serialization.
- Serialize token-cache read/modify/write across cache instances and processes and replace files atomically, preserving other accounts and existing fields.
- Use .NET Framework 4.7.2's `System.Net.Http` reference rather than the older 4.3.4 compatibility NuGet package, avoiding conflicting reference assemblies in independent consumers without changing the library runtime bytes.
- Preserve both operation and restoration failures in live-setting test diagnostics. Native lifetime energy failure regressions cover all three TEDAPI authentication modes; failed fetches continue to throw rather than fabricate zero counters.

No new device commands or runtime dependencies. Existing assembly identity remains `2.0.0.0`. See the [release notes](RELEASE-NOTES.md).

## [2.5.0](https://github.com/oznetmaster/TeslaPowerwallLibrary/releases/tag/v2.5.0) — 2026-11-02

### Added

- Add `GetBatteryLevelAsync` with optional raw/app scaling and forced fresh observations. Missing, malformed, nonnumeric and nonfinite measurements return null; genuine numeric zero is retained. Forced reads bypass measurement caches while retaining authentication, device backoff, cancellation and transport failures.
- Share the existing reserve-floor calculation between the validated API and legacy `LevelAsync`. Preserve the legacy method's signature, caching and parsing defaults so existing callers remain compatible.

## [2.4.0](https://github.com/oznetmaster/TeslaPowerwallLibrary/releases/tag/v2.4.0) — 2026-11-02

### Added

- Expose nullable `SystemStatus.InstantaneousMaxChargePower` and `InstantaneousMaxDischargePower` in watts. June 2024 TEDAPI reads request PW2 TEPOD available-power signals and sum complete measurements by module serial; duplicate and serial-less slots cannot inflate totals. Zero remains a real measurement, while unavailable, invalid or incomplete totals remain null. June 2026 signed queries are unchanged.
- Show available charge and discharge power in the console's `system` output. Owner/Fleet status retains unavailable instantaneous readings as null rather than placeholder zeroes.


### Fixed

- Floor `LevelAsync(scale: true)` at 0% when the raw battery level is at or below the 5% reserve. Raw readings and unavailable values are preserved across all transports.

## [2.3.2](https://github.com/oznetmaster/TeslaPowerwallLibrary/releases/tag/v2.3.2) — 2026-10-30

### Fixed

- Hold TEDAPI solar power through brief `SolarMeterComms` dropouts using complete, configured wired/Wi-Fi remote-meter samples within 60 seconds of the gateway clock. Correct load power by the same delta; preserve genuine zero production outside the alert, unavailable measurements, raw telemetry, measured currents and energy counters.
- Apply the correction to both ordinary power helpers and detailed aggregates. Ordinary polling fetches supplementary data only for eligible alert/solar readings, retains controller power when enrichment fails and preserves cancellation and read-route selection.

### Added

- Nullable `MeterReading.PowerHoldAgeSeconds` identifies corrected solar/load power and the retained sample's age relative to the gateway clock.

## [2.3.1](https://github.com/oznetmaster/TeslaPowerwallLibrary/releases/tag/v2.3.1) — 2026-10-24

### Fixed

- Allow a finite 60-second signed-request lifetime so RSA-4096 signing on slower supported runtimes can complete before delivery. The former 13-second lifetime could expire before transmission and be rejected with `RrorTimeout`. The per-request HTTP timeout is independent.
- Preserve the public API, assembly identity, runtime dependencies and existing key/signature protocol.

## [2.3.0](https://github.com/oznetmaster/TeslaPowerwallLibrary/releases/tag/v2.3.0) — 2026-10-24

### Added

- Request fourteen additional PW2 inverter, thermal-controller and sync-board MSA signals through the June 2024 detailed-controller query. Existing typed component and vitals values retain numeric zero, false, text and null.
- Fill per-battery charged/discharged energy and reactive power only when the complete PW2 package/module layout can be paired unambiguously. Ambiguous layouts leave the new battery readings unavailable.
- Add nullable `SystemStatus.InverterNominalUsablePower`, reported in watts by TEDAPI.

### Fixed

- Populate TEDAPI maximum charge, discharge and apparent power using the configured site kW rating converted to watts, capped by eligible inverter capability where available. Missing or unusable ratings cannot fabricate a maximum-power value.

Existing public signatures, assembly identity, runtime dependencies and classic gateway defaults remain unchanged. Captured query text, signatures and component types are retained; June 2026 queries are not extended. PW3 read-only hardware validation passed on both runtimes; PW2 pairing has offline coverage. See [release notes](RELEASE-NOTES.md).

## [2.2.0](https://github.com/oznetmaster/TeslaPowerwallLibrary/releases/tag/v2.2.0) — 2026-10-17

### Added

- Request 23 additional Powerwall 3 battery-health, inverter, safety and identity signals through the June 2024 TEDAPI query. Preserve reported numeric, text and boolean values and the vendor-signed query captures.
- Typed nullable gateway sync-board uptime and boot estimates, with `GetLocalGatewayUptimeAsync()` and the console's `local-uptime` command. Availability depends on hardware and query version; the June 2026 capture cannot request this signal.
- Typed local site ratings, meter limits, panel current, grid-code metadata and battery commission dates. Desktop details include site metadata and battery-health labels with documented units.
- A separate `GatewayStatus.InstallationDate`, shown separately from boot time in the desktop and console.

### Fixed

- Match both wired and Wi-Fi Tesla remote meters to their configured locations, CT assignments and scaling.
- Stop reporting cloud installation dates as gateway boot times or supplying an invented firmware hash/sync type. TEDAPI status uses its reported firmware hash and supported uptime; unavailable metadata remains null.

Existing public signatures, nullable status-property types and classic gateway defaults are retained. Cloud callers should use `InstallationDate` for installation metadata. Both TEDAPI query formats remain supported; their dates identify captured query sets, and June 2024 remains the default. See [release notes](RELEASE-NOTES.md).

## [2.1.0](https://github.com/oznetmaster/TeslaPowerwallLibrary/releases/tag/v2.1.0) — 2026-10-08

### Added

- Typed local TEDAPI access over signed Powerwall 3 LAN, setup-network Basic and installer bearer transports, with explicit signing-key enrollment through Owner or Fleet.
- Hostname/IP configuration, DNS-SD discovery, LAN address resolution, configurable response caches and opt-in local read failover.
- Typed controller, device, battery, meter, firmware and diagnostic data, plus guarded settings, backup and grid commands.
- `GetPowerReadingsAsync()` and nullable `PowerReadings`, preserving missing telemetry while retaining the existing `PowerAsync()` contract.
- Desktop local connections, detailed telemetry, session control permissions, configurable refresh, hybrid local/cloud history and improved charts; matching console commands on both runtimes.

### Fixed

- Local session handling, cancellation, endpoint cooldowns and cache invalidation after changes.
- Preserve the original configuration outside explicitly requested TEDAPI setting updates.
- Distinguish missing battery-to-home energy from zero when presenting history.

Existing public signatures and classic gateway defaults are retained. See [upgrading to 2.1](UPGRADING-2.1.md) and [local access](LOCAL-ACCESS.md) for compatibility and hardware limits.

## [2.0.0](https://github.com/oznetmaster/TeslaPowerwallLibrary/releases/tag/v2.0.0) — 2026-09-22

### Changed

- Replace Newtonsoft.Json with System.Text.Json attribute mappings. Dynamic result values now use ordinary .NET dictionaries, lists and scalar values. Consumers deserializing library models with Newtonsoft or casting results to Newtonsoft types must migrate; existing raw JSON string APIs remain available.
- Replace log4net with caller-owned Microsoft.Extensions.Logging.ILogger through PowerwallOptions.Logger. The application controls logging category, scopes and providers; the library does not dispose the logger.
- Update local applications and tools to the new serialization and logging APIs. See [migration notes](MIGRATION-SystemTextJson.md).

### Fixed

- Send only requested fields for Cloud/Fleet operation changes; preserve numeric zero reserve and avoid empty writes. Invalidate the backend configuration cache after attempted changes, including partial failures.
- Preserve unscaled reserve values when filling local gateway configuration writes, and reject invalid or unavailable settings.
- Support dictionary-key serialization in merged assemblies.

## [1.2.5](https://github.com/oznetmaster/TeslaPowerwallLibrary/releases/tag/v1.2.5) — 2026-09-15

### Fixed

- Use Tesla's documented Fleet authentication endpoint for refresh, authorization-code and partner-token requests. Refresh requests use form encoding.

- Discover the authenticated Fleet account's region before reading sites. The default is now `auto`; explicit `na`, `eu` and `cn` overrides remain supported. Validate discovered regional endpoints before forwarding credentials. China requires separate registration and an explicit region.

### Added

- Existing-application sign-in in the Setup app, optional encrypted application settings, embedded callback validation and code exchange, and a manual browser fallback.

- The new embedded Fleet sign-in flow has not yet completed end-to-end interactive validation; the manual browser fallback remains available.

## [1.2.4](https://github.com/oznetmaster/TeslaPowerwallLibrary/releases/tag/v1.2.4) — 2026-09-07

[Compare changes][1.2.4]

### Fixed

- `PowerwallCloudClient.SetOperationAsync` (Tesla cloud mode) no longer unconditionally sends `backup_reserve_percent=0` on mode-only operation writes. Previously, changing only the operating mode (`real_mode`) silently zeroed out the site's configured backup reserve. The reserve is now only written when the caller's payload actually includes `backup_reserve_percent`, matching the behavior already present in `PowerwallFleetApiClient`.

## [1.2.3](https://github.com/oznetmaster/TeslaPowerwallLibrary/releases/tag/v1.2.3) — 2026-07-31

[Compare changes][1.2.3]

### Changed

- Removed source-header and license lines that implied shared copyright with the upstream Python `pypowerwall` project; this is an independent .NET implementation, not ported/copied source.

- Added reference-only acknowledgements for `pypowerwall` and `tesla_auth` in the README.

## [1.2.2](https://github.com/oznetmaster/TeslaPowerwallLibrary/releases/tag/v1.2.2) — 2026-07-10

[Compare changes][1.2.2]

### Fixed

- Corrected inaccurate `PackageReleaseNotes`: a Client Secret is not required for FleetAPI connect.

## [1.2.1](https://github.com/oznetmaster/TeslaPowerwallLibrary/releases/tag/v1.2.1) — 2026-07-10

[Compare changes][1.2.1]

### Fixed

- Corrected stale `PackageReleaseNotes` that still described the 1.1.1 refactor.

## 1.2.0 — 2026-07-10

[Compare changes][1.2.0]

### Added

- Tesla FleetAPI support (token-based access using a caller-supplied Client ID and refresh token).

- Standalone `TeslaPowerwallLibrary.Setup` WPF wizard for Tesla cloud login and FleetAPI partner token/registration/PEM verification/authorize/code exchange.

## [1.1.1](https://github.com/oznetmaster/TeslaPowerwallLibrary/releases/tag/v1.1.1) — 2026-07-08

[Compare changes][1.1.1]

### Changed

- Replaced hand-written JSON parsing with typed models across the cloud, local, and login layers.

## [1.1.0](https://github.com/oznetmaster/TeslaPowerwallLibrary/releases/tag/v1.1.0) — 2026-07-08

[Compare changes][1.1.0]

### Added

- `HistoryPeriod` enum for typed calendar-history APIs.

- Calendar-history endpoints now return JSON-populated typed models (energy, power, state of energy, self-consumption, backup) instead of raw JSON; console and app updated accordingly.

### Fixed

- Formatting errors.

## 1.0.3 — 2026-07-07

[Compare changes][1.0.3]

### Added

- Storm Watch cloud control (read/set) across the library, console, and app.

## 1.0.2 — 2026-07-06

[Compare changes][1.0.2]

### Fixed

- `CloudTokensRefreshed` gating for refresh-token-only bootstrap.

## 1.0.1 — 2026-07-06

[Compare changes][1.0.1]

### Changed

- Use stable `Microsoft.Bcl.AsyncInterfaces`/`Microsoft.Bcl.Memory` 10.0.9 instead of the 11.0.0 preview.

## 1.0.0 — 2026-07-06

[Compare changes][1.0.0]

Initial stable release.

## 0.2.0-preview — 2026-07-06

[Compare changes][0.2.0-preview]

### Added

- DocFX API reference and usage article for `TeslaPowerwallLibrary.Login`.

### Changed

- Made credential cache optional.

- Proper handling of email for credentials.

### Fixed

- Trademark notice issue.

- Battery label display.

## 0.1.0-preview1 — 2026-07-05

[Compare changes][0.1.0-preview1]

Initial public preview release, including:

- Local network access to the Powerwall gateway (status, power flow, history, and control).

- Tesla Owners (cloud) API access, including interactive OAuth login and token persistence.

- Separate `TeslaPowerwallLibrary.Login` library for Tesla cloud login.

- `TeslaPowerwallLibrary.App` WPF desktop app with live energy charts and site/account management.

- `TeslaPowerwallLibrary.TestConsole` command-line/interactive test harness.

[1.2.4]: https://github.com/oznetmaster/TeslaPowerwallLibrary/compare/v1.2.3...v1.2.4
[1.2.3]: https://github.com/oznetmaster/TeslaPowerwallLibrary/compare/v1.2.2...v1.2.3
[1.2.2]: https://github.com/oznetmaster/TeslaPowerwallLibrary/compare/v1.2.1...v1.2.2
[1.2.1]: https://github.com/oznetmaster/TeslaPowerwallLibrary/compare/v1.2.0...v1.2.1
[1.2.0]: https://github.com/oznetmaster/TeslaPowerwallLibrary/compare/v1.1.1...v1.2.0
[1.1.1]: https://github.com/oznetmaster/TeslaPowerwallLibrary/compare/v1.1.0...v1.1.1
[1.1.0]: https://github.com/oznetmaster/TeslaPowerwallLibrary/compare/v1.0.3...v1.1.0
[1.0.3]: https://github.com/oznetmaster/TeslaPowerwallLibrary/compare/v1.0.2...v1.0.3
[1.0.2]: https://github.com/oznetmaster/TeslaPowerwallLibrary/compare/v1.0.1...v1.0.2
[1.0.1]: https://github.com/oznetmaster/TeslaPowerwallLibrary/compare/v1.0.0...v1.0.1
[1.0.0]: https://github.com/oznetmaster/TeslaPowerwallLibrary/compare/v0.2.0-preview...v1.0.0
[0.2.0-preview]: https://github.com/oznetmaster/TeslaPowerwallLibrary/compare/v0.1.0-preview1...v0.2.0-preview
[0.1.0-preview1]: https://github.com/oznetmaster/TeslaPowerwallLibrary/releases/tag/v0.1.0-preview1
