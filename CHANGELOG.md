# Changelog

## 1.3.1 — 2026-12-22

- Fixed Smart Video HDR opening a separate VLC window for every file. Subsequent Explorer opens play immediately in the same managed VLC 3.0 window.
- Recreate the video output when switching between SDR and HDR. Keep HDR active between HDR movies and release the video demand when switching to SDR or closing VLC.
- Preserve manual HDR overrides, other active HDR users and the original display state. Serialize rapid opens and reject uncertain VLC targets.

## 1.3.0 — 2026-11-07

**Smart Video HDR** adds opt-in automatic Windows HDR management for HDR10/HLG MKV/MP4 movies opened in VLC.

- Detect metadata with bundled MediaInfo, enable/confirm HDR before playback and restore the original state when the controlled VLC process closes.
- Support Explorer double-click opening, background cold start and independent VLC monitoring; coordinate video demands with existing game sessions.
- Preserve the v1.2.4 display-reconnection and manual-override safeguards and existing game launch/IPC/shortcut behavior.
- Show a minimal v1.3.0 label and preserve standard VLC file icons via the application's DefaultIcon registration. Keep UserChoice under Windows control.
- Update English/Russian documentation, release screenshots and component notices.
- Run WEBP integration tests on a Windows 11 CI runner instead of filtering them out on Windows Server. Add portable startup and metadata checks without accessible installed SDKs.
- Validation: 188/188 local tests, 17/17 user acceptance checks on Windows 11 / MO34WQC2. HLG has automated coverage but no confirmed physical playback test. No claim is made for every hardware/driver/reconnect scenario.

[Release notes](docs/V1.3.0-RELEASE-NOTES.md) · [Smart Video HDR details](docs/SMART-VIDEO-HDR.md).

## 1.2.4 — 2026-11-06

**Stability Hotfix — critical fix: HDR not restored after monitor disconnect/reconnect.**

- Temporary monitor disconnections no longer automatically trigger `ManualOverride`; the original HDR state and session ownership are retained while the display is unavailable.
- Re-identify the returning display using its Windows device path and EDID fingerprint. A changed path additionally requires a unique, non-placeholder hardware identifier; ambiguous matches never become fallback write targets.
- Defer restoration when the last game exits with the monitor disconnected, bounded to 10 minutes / 120 topology probes. Preserve manual HDR changes and the existing three-write retry limit.
- Add reconnect, delayed restoration, identity, persistence and manual-override regression tests and diagnostic events. Three key regressions reproduce on the old engine and pass with the fix.
- Validation: all 122 local automated tests passed (92 Core + 30 Windows, no skips). The user confirmed all eight steps of the primary scenario on a Gigabyte MO34WQC2 / Windows 11 using `1.2.4-local.1`: HDR OFF → launch game → HDR ON → physically turn monitor off → turn it on → exit game → HDR OFF. Other hardware-reconnection scenarios have not all been physically tested.
- No additional interface or cover behavior changes. Recommended update for v1.2.3 users. [RCA and safeguards](docs/HDR-RECONNECT-RCA-1.2.4.md).

## 1.2.3 — 2026-11-04
- Retained manual cover selection as the requested fallback: keyless Steam automation is not implemented because permission for the proposed undocumented source was not confirmed.
- Moved cover selection exclusively into the game menu, removed the large placeholder button and clarified the manual workflow in RU/EN settings.
- Clear stale source attribution when replacing artwork with a local file.
- Added three local cover regression tests; all 86 tests pass. Documented real Steam search IDs and CDN HEAD results separately from unperformed image-download validation.

## 1.2.2 — 2026-11-04
- Rebuilt game cards with 180 px width, full 2:3 cover areas, rounded artwork, compact actions and adaptive wrapping. EXE-only games use a separate neutral placeholder with a direct cover picker.
- Unified library status, aligned search/actions, added explicit grid/list buttons and moved Exit into the overflow menu while preserving tray exit.
- Reworked settings into grouped rows with descriptions and right-aligned controls; fixed translated ComboBox selection labels when changing language.
- Validated PNG/JPG/WEBP decoding and cache repair, including fallback from missing/corrupt artwork without changing game records. Added five Windows test cases; all 83 tests pass.
- Captured actual Release GUI in Russian/English, dark/light, compact navigation, list and game menu. HDR, launch, IPC, shortcut, tray and process-monitor implementations remain unchanged.

## 1.2.1 — 2026-11-04
- Added read-only per-game taskbar identity diagnostics in English and Russian, with window selection, refresh, native return codes and explicit copying of paths.
- Added a PID-based diagnostic CLI and three Windows tests without changing HDR, IPC, launch or shortcut identity behavior.
- Documented the actual Hell is Us launcher/window identity readings and the unresolved grouping limitation. This release does not claim to merge its two taskbar buttons.

## 1.2.0 — 2026-11-04
- Rebuilt the WinUI interface around Library, Settings, Diagnostics and About, with adaptive navigation and standard Mica/theme resources.
- Added portrait cards, search, a real list view, empty states and compact HDR/display/monitoring status.
- Added immediate persistent English/Russian/System language and independent System/Light/Dark themes.
- Added the approved monitor/HDR/gamepad logo, eight transparent PNG sizes and a multi-resolution ICO.
- Kept original game shortcut icons, with branded fallback when the game has no extractable icon.
- Simplified manual taskbar pinning: create/reuse link, select it in Explorer, show short instructions without claiming pin success.
- Preserved unknown settings/library/envelope fields and refused to overwrite future schema versions.
- Added localization/migration/session-preservation tests, bilingual documentation, dependency notices and an artifact-only Windows CI workflow.
- Preserved the 1.1 HDR engine, HDR API, launch sequence and current-user single-instance IPC.

## 1.1.0
- Added stable per-game HDR shortcuts, GameId command-line activation, background cold start and warm IPC.
- Confirmed HDR ON, waited one second, dispatched the existing launcher and restored the session after actual game exit.
- Investigated secondary-tile restrictions on unpackaged Windows 11 and verified the manual Shell pin action.

## 1.0.0
- Initial native portable manager: HDR sessions, process monitoring, tray, library, startup, covers and diagnostics.
