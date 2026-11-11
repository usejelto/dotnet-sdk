using System;
using System.IO;

internal static class ContractsLocation
{
    internal static string? Find()
    {
        // ruleid: jelto-contracts-from-env-only
        var sibling = Path.GetFullPath("../contracts");
        // ruleid: jelto-contracts-from-env-only
        var nested = Path.Combine(AppContext.BaseDirectory, "../../jelto-contracts/spec");
        // ruleid: jelto-contracts-from-env-only
        var combined = Path.Combine(Environment.CurrentDirectory, "..", "contracts");
        // ruleid: jelto-contracts-from-env-only
        var windows = @"..\contracts";
        _ = (sibling, nested, combined, windows);

        // ok: jelto-contracts-from-env-only
        var fromEnv = Environment.GetEnvironmentVariable("JELTO_CONTRACTS_DIR");
        // ok: jelto-contracts-from-env-only
        var local = Path.Combine(Environment.CurrentDirectory, ".contracts");
        // ok: jelto-contracts-from-env-only
        var vendored = Path.GetFullPath("../vendor/quality/quality.mk");
        _ = (local, vendored);
        return fromEnv;
    }
}
