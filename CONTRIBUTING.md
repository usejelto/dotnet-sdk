# Contributing to Jelto for .NET

Bug reports, documentation corrections, examples and focused code changes are
welcome. Participants follow our [Code of Conduct](CODE_OF_CONDUCT.md).

## Start a contribution

Search [existing issues](https://github.com/usejelto/dotnet-sdk/issues) before opening one. Use a bug report for
reproducible failures, a feature request to explain a use case, or a blank issue
for questions and documentation feedback. Discuss substantial features and
breaking changes before implementing them. Small fixes can go straight to a PR.

Send security reports privately as described in [SECURITY.md](SECURITY.md).
For installation and account help, see [SUPPORT.md](SUPPORT.md).

## Local development

.NET SDK 10.0.404 or a later 10.0.4xx patch, as `global.json` pins (it builds the `net8.0` package; the tests run on .NET 8 and .NET 10, and the conformance host on .NET 10; install the .NET 8 runtime too), Make, Python 3.11 or later for release tooling, and the Go toolchain required by the contracts archive. Set `DOTNET=/absolute/path/to/dotnet` when the executable is not on PATH.

Fork and clone this repository, create a branch from `main`, and run commands
from this component's root. The standalone checkout contains its build inputs;
you do not need the private Jelto backend.

Shared conformance needs a verified Jelto contracts **0.1.11** archive. Download
it and its checksum from the [contracts releases](https://github.com/usejelto/contracts/releases)
when published, then install it into an empty directory:

```sh
python3 vendor/test-tools/install.py /absolute/path/jelto-contracts-0.1.11.zip SHA256 /absolute/path/contracts --version 0.1.11
export JELTO_CONTRACTS_DIR=/absolute/path/contracts
```

Replace `SHA256` with the checksum from that release. Use the Go version in the
archive's `go.mod`. Before the first public release, obtain the reviewed archive
from the maintainer. Monorepo contributors may explicitly point
`JELTO_CONTRACTS_DIR` at the local contracts root. Builds must not discover a
sibling checkout implicitly.

```sh
make test
make conformance-twice
make package
make verify-examples
```

Run the smallest relevant checks while iterating, then the affected gates above.
Documentation-only changes need link and example review; SDK behavior or wire
changes require the appropriate tests and two consecutive conformance passes
before certification. Package changes must also pass packaging checks.

Keep regressions in the executable `Jelto.Tests/` suite. `make test` includes
C11 budgets; `make package` checks C19 reproducibility. `make verify-examples`
compiles the pinned guide snippets and exercises a consumer of the local package.
For WPF, WinForms and Avalonia framework builds, also run
`python3 verify-examples.py --desktop` after packaging (set `DOTNET` in the
environment if needed). Do not edit `vendor/jelto/` or `vendor/test-tools/` directly; propose a
change to the authoritative input and update its version and checksums. Use the
contracts wire and conformance specifications for expected behavior.

## Checks and exceptions

`make check` is the whole gate, and the command CI runs on Linux. It runs `format-check`, `test`, `build`, `verify-examples` and `security`. `make hooks`
enables two Git hooks once per clone: `commit-msg` rejects a subject that is
not a Conventional Commit, and `pre-commit` runs gitleaks over the staged
changes. Do not bypass them with `--no-verify`.

The security targets run separate programs, not project dependencies.
`vendor/quality/tools.json` pins each one's exact version and SHA-256; the first run
downloads and verifies it into `~/.cache/jelto-tools` (`JELTO_TOOLS_DIR`
overrides the location), and `make tools` installs them all ahead of time.
`vendor/quality/` is a checksummed snapshot of the contracts repository's
`tools/quality/`; change it there, not here.

| Target | Tool | What it checks |
|---|---|---|
| `make build`, `make test` | .NET analyzers | the recommended code-quality rules (`AnalysisLevel` `latest-recommended` in `Directory.Build.props`), and private members nothing uses or reads (IDE0051, IDE0052 in `.editorconfig`), every finding an error |
| `make format-check` | dotnet format | whitespace and code style of each project against `.editorconfig` (`dotnet format <project>` applies them) |
| `make secrets` | gitleaks | the whole Git history for credentials |
| `make workflow-audit` | actionlint, zizmor | workflow syntax, script injection, permissions and pinning |
| `make sast` | opengrep | the community C#, .NET and Unicode rules, and the project's own rules in `.opengrep/` (each with its test cases beside it) |

When a check reports something, fix a real problem in the same change. A
deliberate exception, or a finding the tool got wrong, is marked at the one
place it applies, with the reason beside it:

- .NET analyzers: `#pragma warning disable <id> // <reason>` above the one
  line and `#pragma warning restore <id>` below it, or
  `[SuppressMessage("<category>", "<id>", Justification = "<reason>")]` on the
  one member (the same for IDE0051 and IDE0052);
- dotnet format: `#pragma warning disable format // <reason>` above the lines
  and `#pragma warning restore format` below them;
- opengrep: `// nosemgrep: <rule-id> -- <reason>` at the end of the finding's
  first line (`#` in YAML and the Makefile);
- gitleaks: a `.gitleaks.toml` allowlist entry naming the one literal and why;
- zizmor: `# zizmor: ignore[<audit>]` on the line, with the reason above it;
- OSV-Scanner: an `[[IgnoredVulns]]` entry in `osv-scanner.toml` with a
  `reason` and an `ignoreUntil` date.

Never disable a rule, a file or a directory wholesale, and never relax a
threshold to make a check pass.

## Review and acceptance

Keep changes focused and match the surrounding style.
Follow the existing C# naming and nullable annotations. Preserve the dependency-free runtime package.
Add regression coverage for behavior changes. Do not update expected values just to match a
failing implementation, and do not edit generated or vendored inputs by hand.

Use a scoped Conventional Commit title, such as `fix(dotnet): clarify retry handling` or `docs(dotnet): explain local installation`. Describe the problem,
the resulting behavior, relevant issue/specification, compatibility impact and
exact verification commands with results. Include screenshots for visible UI
changes. State when a check was not run and why. A separate specification change
should precede its implementation; fixture expectation changes need a separate
commit explaining their derivation.

Use synthetic data in examples and reports. Never include credentials, customer
payloads or IP addresses in public logs. Contributions must preserve Jelto's
privacy boundaries: no IP storage or logging, and no row-level identifier that
joins a website visitor to an app install.

Taha Bozdemir reviews scope, correctness, tests and compatibility, and decides
whether to merge. Review is best effort with no guaranteed turnaround. Maintainers
may request changes or decline work outside the component's purpose; explain
tradeoffs in the issue or PR so future contributors can follow the decision.

## Licensing and releases

Submit only work you have the right to contribute, under this repository's
[MIT license](LICENSE). Preserve third-party notices and the Contributor Covenant
attribution. Jelto names, logos, mascots and original brand artwork are excluded
from the software license; no trademark rights are granted. No separate CLA or
DCO sign-off is required.

Maintainers publish releases using [RELEASING.md](RELEASING.md). Local packaging
does not publish, and a successful test run is not a release announcement.
