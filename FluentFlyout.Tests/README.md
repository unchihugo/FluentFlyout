# Media app detection tests

These MSTest cases call the checked-out application's public `MediaPlayerData` API
in a separate probe process. They do not replace the resolver or require changes
to production code. Add the test project to another branch to compare it.

In Visual Studio, select **Debug / x64**, rebuild the solution, and run
`FluentFlyout.Tests` in Test Explorer. Alternatively:

```powershell
dotnet test FluentFlyout.Tests\FluentFlyout.Tests.csproj -p:Platform=x64 --logger "trx;LogFileName=media.trx"
```

Tests describe desired behavior, so failures on existing implementations are
expected. Compare individual data rows, not just totals. The `Name`, `Process`,
and `Icon` rows test each property independently; a name failure does not hide a
process or icon result. The test output records the loaded resolver assembly's
path and SHA-256, and checks it against the probe's built project reference.
Record the branch and commit as well when comparing runs.
Rebuild after switching branches: the assembly fingerprint identifies the binary
actually used, but by itself does not prove which sources produced it.

The tests launch real fixture processes and create temporary per-user Start Menu
shortcuts with unique IDs. Windows Shell must index them, so an interactive
Windows desktop is required. Do not run multiple copies of the suite at the
same time: process enumeration and Shell registration are system-wide.
Fixtures exit on cleanup or after two minutes; an interrupted run may leave
`FluentFlyout.Tests.*` shortcut folders in the user's Programs folder.

## Scenarios and scope

- [#1244](https://github.com/unchihugo/FluentFlyout/issues/1244): a
  Yandex-style ID, localized executable path, and Telegram Desktop path
  collision. The test uses a unique synthetic ID rather than replacing a real
  app's registration.
- [#182](https://github.com/unchihugo/FluentFlyout/issues/182): registered
  browser-hosted apps with different shortcut names and icons sharing one
  executable, plus another host and a hidden desktop competitor. The expected
  distinct PWA name and icon are intentional product requirements, separate
  from correct host process selection.
- [#1400](https://github.com/unchihugo/FluentFlyout/pull/1400): unregistered
  extension-style IDs where a browser's whole brand directory competes with a
  desktop app whose directory contains the brand. Both launch orders and
  visible or background-only competitors are exercised. Multiple IDs are
  resolved repeatedly in one probe to expose cache interactions.
- [#949](https://github.com/unchihugo/FluentFlyout/issues/949): an opaque
  browser-style ID registered to a browser fixture. Exact-name, background,
  inaccessible, and exited process cases cover additional boundaries.

Each fixture executable has a real path and file description; the two fixtures
have different executable icons. Icon tests compare normalized rendered pixels
with the expected icon, rather than merely checking for a non-null image.
Registered PWA tests assign distinct executable icons to their shortcuts; they
do not establish that every browser or Windows version registers PWAs in this
form.

These are controlled simulations, not recordings of installed browsers. IDs are
modeled on reports rather than captured from real sessions. The fixtures do not
create SMTC sessions or audio streams, and do not test active-audio tie-breaks,
real browser multi-process ownership, actual PWA registrations, packaged apps,
window activation, or every cache lifecycle. Passing tests establish the stated
fixture behaviors, not correctness for every real app or environment. Validate
those remaining cases with real applications and captured session/registration
data before making broader claims.
