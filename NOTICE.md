# Third-party notices

Portions of `lib/` (restart functionality: agent-tool.js, client.js, config-store.js, cooldown.js, environment.js, guard.js, helper-src.js, platform-auth.js, receipt.js, schema.js, tasks.js, version.js and the restart parts of index.js) are adapted from:

- Project: dsh-restart-now
- Repository: https://github.com/Mr54233/dsh-restart-now
- Version referenced: 1.5.6 (repository main branch snapshot)
- Author: Mr54233
- License: MIT (as declared in the upstream package.json)

Adaptations: module, route, configuration-file, receipt-file, temp-script and UI identifier prefixes were renamed to `dsh-desktop-kit`; local UI display strings were renamed to 桌面工具包 / Desktop kit; the upstream restart modules are assembled with the local Win32 window-memory module in a single bundle. All upstream liability/attribution notices remain applicable to the adapted portions under the MIT license.

The window-memory module (`lib/window-memory.js`, `native/WindowMemoryHelper.cs`, compiled helper) is original work created for this plugin and has no third-party runtime dependencies.
