using System.Runtime.CompilerServices;

namespace LastMile.Shipments.ContractTests.Infrastructure;

// =====================================================================================================================
// APPROVED CONTRACTS: the agreement, written down and checked into git
// ---------------------------------------------------------------------------------------------------------------------
// A contract test compares "what the code produces TODAY" with "what was AGREED". The agreement has to live somewhere
// that doesn't change by accident when the code changes. Here, that's JSON files in the Approved/ folder.
//
//   Approved/
//     shipment.lifecycle.v1/
//       ShipmentCreated.schema.json     ← the approved JSON Schema of each event ShipmentService publishes
//       ShipmentDispatched.schema.json
//       ...
//
// Why files and not C#? If the contract were the C# record itself, renaming a property would change the code AND
// the "contract" in the same keystroke, and the test would happily agree with itself. A snapshot only changes when a
// human deliberately approves it, and that change shows up in code review as a diff on Approved/*.json, which is
// exactly where the reviewer should stop and ask "who consumes this?".
//
// THE APPROVAL WORKFLOW
//   * Normal run:             any difference from the approved file fails the test.
//   * APPROVE_CONTRACTS=1:    differences that are SAFE (additive) are written to Approved/ so you can commit them.
//                             BREAKING differences are never written: the test still fails. A breaking change
//                             needs a new topic version (.v2), not an approval (documents/kafka-architecture.md §4).
//
//   APPROVE_CONTRACTS=1 dotnet test tests/Contracts/ShipmentService.ContractTests
// =====================================================================================================================

public static class ApprovedContracts
{
    public static bool ApproveMode => Environment.GetEnvironmentVariable("APPROVE_CONTRACTS") == "1";

    /// <summary>
    /// The SOURCE folder Approved/, not bin/Debug/.../Approved. Approving has to update the files you commit, so we
    /// find the folder from this source file's own path, which the compiler fills in via [CallerFilePath].
    /// </summary>
    public static string Folder { get; } = Path.GetFullPath(Path.Combine(SourceDir(), "..", "Approved"));

    public static string PathFor(string topic, string eventType) => Path.Combine(Folder, topic, $"{eventType}.schema.json");

    public static string? Read(string topic, string eventType)
    {
        var path = PathFor(topic, eventType);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    public static void Write(string topic, string eventType, string content)
    {
        var path = PathFor(topic, eventType);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content + Environment.NewLine);
    }

    private static string SourceDir([CallerFilePath] string file = "") => Path.GetDirectoryName(file)!;
}
