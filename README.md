# Jelto for .NET

Dependency-free desktop analytics for .NET 8+ on Windows, macOS and Linux.

The package is published on NuGet as `Jelto`. Add it to your desktop project:

```sh
dotnet add package Jelto
```

To build a local package instead, install .NET SDK 8, Python 3.11 or later and
Make, run `make package` from this component's source root, and add
`--source /absolute/path/to/artifacts` to the command above.

```csharp
using Jelto;

JeltoClient.Initialize("YOUR_PRODUCT_ID", app: "desktop", installOrigin: InstallOrigin.New);
JeltoClient.Track("project_created");
JeltoClient.SetProps(new Dictionary<string, string> { ["license"] = "paid" });
JeltoClient.Onboarding("permissions", "ok");
```

`InstallOrigin.New` is for an app that had no users before Jelto; otherwise see the
[existing-app guide](https://jelto.io/docs/start/existing-app).

Replace `YOUR_PRODUCT_ID` with your product ID (for example `prd_8f3kq2m9x1`) and
`desktop` with your app slug registered under **Settings → Installation → Apps**. Custom
event names and property keys are discovered when Jelto first receives them; they do
not need to be registered first. Initialize only after
telemetry may start. The SDK creates a random install ID, sends a heartbeat when the
UTC day or the device's local day changes, and queues the
install claim immediately on first initialization. One product/app per process. Optional named `app` and `endpoint`
arguments select a registered slug and a custom ingest URL; otherwise the endpoint is
`JELTO_ENDPOINT` or `https://in.jelto.io/v1/e`.

For an app with existing users, derive the classification for each installation from
your saved first-launch or onboarding state, read before changing it:

```csharp
// origin is InstallOrigin.Existing, New or Unknown, chosen from your saved state as below.
JeltoClient.Initialize("YOUR_PRODUCT_ID", app: "desktop", installOrigin: origin);
```

Use `InstallOrigin.Existing` when that state shows the installation predates Jelto,
`InstallOrigin.New` only when the host knows this is the app installation's first
launch, and `InstallOrigin.Unknown` when unsure. Omitting the argument also sends
unknown. Never hardcode one value for every installation of an existing app.
Retention, onboarding and license-conversion reports count only installations
marked new. A missing onboarding-complete flag alone does not prove a new installation.
Only the category is sent on the install claim, never a date or onboarding history.
It remains fixed across retries and relaunches; older claims without it stay
unknown. `Reset()` creates an unknown claim. `Disable()` followed by initialization
can capture a newly supplied category. Do not put `install_origin` in `SetProps`;
heartbeats never carry it.

At initialization the SDK compares the entry assembly's displayed version with its persisted
last known version. A change, including a downgrade, queues `app_updated` with `from_version`
and `to_version`, retaining the install ID and leaving install counts unchanged. First launch
and migration from older SDK state establish a baseline. Missing, blank or overlong versions
do not change it. Updates are detected even after that day's heartbeat has already been sent;
offline retries retain the transition's original ID, time and app metadata. This built-in event
requires no registration and is available through `goal:app_updated` (installs that updated)
and `goal_completions:app_updated` (transitions), with version property breakdowns.

`JeltoClient.InstallId` exposes the ID for privacy requests. `Reset()` rotates it and clears old
events while retaining install properties. `Disable()` cancels delivery and wipes local state;
call `Initialize` to opt in again. Nothing is collected before initialization. Do not send names,
email addresses, IP addresses or a shared web/app identifier in event properties.

Storage uses the current user's local application-data directory, partitioned by entry assembly,
product and app slug. The slug is a label, not an identity: when a release adds, changes or removes
it, the SDK moves the existing state along and the install stays the same install. It does so only
when exactly one other slug has state and no running process uses it. If two apps share an entry
assembly name, give the second its own assembly name or state directory; otherwise its first launch
can take over the first app's install. `JELTO_STATE_DIR` replaces the whole directory. Give each live
process its own directory; another writer leaves analytics inactive. Disk failures are contained. The queue
is bounded to 1,000 events/1 MiB and drops oldest events first. A process-exit flush waits at most
600 ms; abrupt exits rely on journal recovery at the next launch. Framework background adapters
are outside this release. Supported process architectures are x64, arm64 and x86 where .NET
supports them. Mobile, Unity, .NET Framework and server API clients are outside v1.

`JeltoClient.Debug = true` or `JELTO_DEBUG=1` prints payloads and diagnostics to stderr.

See the [integration guide](https://jelto.io/docs/sdk/dotnet) for WPF, WinForms and
Avalonia examples; a pinned copy is in `vendor/jelto/dotnet.md` in the source repository.
Local packaging does not publish. The tag release workflow publishes to NuGet.org
after the bootstrap and trusted-publishing setup in RELEASING.md.

## Verify it works

1. Set `JeltoClient.Debug = true` before `Initialize` (or set `JELTO_DEBUG=1`); payloads and diagnostics print to stderr. Turn it off before distributing a build.
2. Run the app, let it initialize analytics, and keep it open for about 10 seconds.
3. In the Jelto dashboard, open **Settings → Installation → Apps**; your app shows **Receiving app activity**.

## Development

- `make test`: executable, dependency-free regression suite and C11 budgets.
- `make conformance`: shared wire and lifecycle harness (run twice before certification).
- `make package`: NuGet package, reproducible-build comparison and CHECKSUMS.

The test/conformance assemblies access internal inspection seams through InternalsVisibleTo;
those seams are not public configuration APIs. SDK version: 0.2.7. License: MIT.

Run these commands from the SDK directory. Shared conformance requires
`JELTO_CONTRACTS_DIR` pointing to an extracted Jelto contracts **0.1.11** archive.
`make verify-examples` compiles the pinned guide in `vendor/jelto/dotnet.md`
against the local package. Its manifest records the canonical guide and hash;
refresh it from the source repository instead of editing the snapshot.

## Repository CI and releases

The component-owned workflows become active when this directory is the
repository root. CI runs local package tests; release CI additionally requires
conformance twice and the configured contracts pin where applicable.
See [RELEASING.md](https://github.com/usejelto/dotnet-sdk/blob/main/RELEASING.md) for initial publication, trusted publishing,
version tags, and retries. Publishing stays disabled until explicitly configured.

## Community and license

Questions, bug reports and documentation improvements are welcome. See
[Support](https://github.com/usejelto/dotnet-sdk/blob/main/SUPPORT.md),
[Contributing](https://github.com/usejelto/dotnet-sdk/blob/main/CONTRIBUTING.md),
[Code of Conduct](https://github.com/usejelto/dotnet-sdk/blob/main/CODE_OF_CONDUCT.md), and
[Security policy](https://github.com/usejelto/dotnet-sdk/blob/main/SECURITY.md).
Contact [taha@jelto.io](mailto:taha@jelto.io) for anything else.

Jelto-owned software and associated documentation use the [MIT license](LICENSE).
Third-party materials retain their own terms, including the Contributor Covenant
attribution. Jelto names, logos, mascots and original brand artwork are excluded
from the software license; no trademark rights are granted.

## Specification references

Source comments cite `spec/wire-v1.md` (the wire contract: envelope, fields, statuses,
retry rules) and `spec/sdk-conformance.md` (the behavioural contract, whose `C…` and `W…`
identifiers name conformance scenarios). Neither file ships in this repository: both live in
the public contracts repository at <https://github.com/usejelto/contracts/tree/main/spec>.
A comment that states a rule in words and then cites a section is pointing at the normative
text for that rule.
