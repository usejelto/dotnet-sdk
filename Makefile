.DEFAULT_GOAL := test
.PHONY: build test conformance conformance-run conformance-twice package verify-examples security check format-check

# The shared quality targets (hooks, tools, secrets, osv, workflow-audit, sast)
# arrive from the contracts repository as a checksummed snapshot; `make inputs`
# in the backend refreshes it, and nothing edits it here.
include vendor/quality/quality.mk
# opengrep community rules for C# (language security and correctness, and the
# .NET cryptography and configuration rules), and the Unicode rule for
# bidirectional control characters, which covers C#, Python, JSON and YAML.
QUALITY_COMMUNITY_RULES = csharp/lang/security csharp/lang/correctness csharp/dotnet/security generic/unicode/security
DOTNET ?= dotnet
JELTO_CONTRACTS_DIR ?=
JELTO_CONTRACTS_VERSION = $(shell python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["version"])' "$(JELTO_CONTRACTS_DIR)/spec/contracts/manifest.json")
CONFORMANCE_HOST = $(if $(filter Windows_NT,$(OS)),$(CURDIR)/ConformanceHost/bin/Release/net10.0/ConformanceHost.exe,$(CURDIR)/conformance-host)

build:
	DOTNET_CLI_TELEMETRY_OPTOUT=1 $(DOTNET) build ConformanceHost -c Release -p:UseSharedCompilation=false

# The package targets net8.0, so the tests run on that runtime as well as on
# the .NET 10 runtime the build uses.
test:
	DOTNET_CLI_TELEMETRY_OPTOUT=1 $(DOTNET) run --project Jelto.Tests -c Release --framework net8.0 -p:UseSharedCompilation=false
	DOTNET_CLI_TELEMETRY_OPTOUT=1 $(DOTNET) run --project Jelto.Tests -c Release --framework net10.0 -p:UseSharedCompilation=false

conformance: build
	$(MAKE) conformance-run

# The runner invocation alone, for a tree `build` has already produced.
conformance-run:
	@test -n "$(JELTO_CONTRACTS_DIR)" || { echo 'Set JELTO_CONTRACTS_DIR to a verified Jelto contracts archive.' >&2; exit 1; }
	DOTNET="$(DOTNET)" go -C "$(JELTO_CONTRACTS_DIR)" run ./spec/conformance/runner -contracts-version "$(JELTO_CONTRACTS_VERSION)" -host "$(CONFORMANCE_HOST)"

# spec/sdk-conformance.md §1: every scenario passes on a clean machine, twice.
# The passes share nothing -- each runner starts its own mockd on port 0 with a
# private control socket and gives every scenario a fresh JELTO_STATE_DIR under
# its own temporary directory. Windows runners execute the passes serially:
# competing .NET processes caused unrelated init/flush/backoff deadlines to miss
# their unchanged conformance limits. Other platforms run both passes concurrently.
conformance-twice: build
ifeq ($(OS),Windows_NT)
	$(MAKE) conformance-run
	$(MAKE) conformance-run
else
	$(MAKE) conformance-run > "$${TMPDIR:-/tmp}/jelto-conformance-$$$$.log" 2>&1 & pid=$$!; \
	$(MAKE) conformance-run; second=$$?; \
	wait $$pid; first=$$?; \
	echo; echo '--- first pass (ran concurrently with the one above) ---'; \
	cat "$${TMPDIR:-/tmp}/jelto-conformance-$$$$.log"; rm -f "$${TMPDIR:-/tmp}/jelto-conformance-$$$$.log"; \
	test "$$first" -eq 0 && test "$$second" -eq 0
endif

package:
	DOTNET="$(DOTNET)" python3 pack.py

# Consumers on both supported frameworks compile the documented examples
# against the package just built.
verify-examples: package
	DOTNET="$(DOTNET)" python3 verify-examples.py --framework net8.0
	DOTNET="$(DOTNET)" python3 verify-examples.py --framework net10.0

# The whole gate: what to run before a pull request, and what the Linux row of
# CI runs; the Windows row repeats the platform-sensitive part. Conformance
# twice runs beside it in CI on release or on request. The package has no
# PackageReference and so no lockfile, which leaves OSV-Scanner nothing to read.
check: format-check test build verify-examples security

# dotnet format verifies whitespace and code style against .editorconfig (and
# repeats the analyzers the build runs). It skips referenced projects, so each
# project is checked on its own; `dotnet format <project>` applies the fixes.
FORMAT_PROJECTS = Jelto Jelto.Tests ConformanceHost
format-check:
	@status=0; for project in $(FORMAT_PROJECTS); do \
		echo "dotnet format --verify-no-changes $$project"; \
		DOTNET_CLI_TELEMETRY_OPTOUT=1 $(DOTNET) format --verify-no-changes "$$project" || status=1; \
	done; exit $$status

security: secrets workflow-audit sast
