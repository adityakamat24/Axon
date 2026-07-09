using Xunit;

namespace Axon.Tests;

/// <summary>
/// Serializes every test that mutates the process-wide static <c>LocalSttService.ModelRootOverride</c>
/// (LocalSttServiceTests, LocalSttPhoneAdapterTests, MeetingNotesToolsTests). That override forces
/// <c>IsModelInstalled</c> deterministically, but it is a STATIC field: run in parallel, one class's
/// set/restore races another's, so a test can observe the wrong install state (e.g.
/// MeetingNotesToolsTests.Start_When_Model_Missing_Is_Honest_Error saw the model as "installed" and tried
/// to build a recognizer — an 8s hang then failure under full-suite load, 3/3 green standalone). A single
/// non-parallel collection removes the shared-static race without weakening any assertion.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LocalSttSerialCollection
{
    public const string Name = "local-stt-serial";
}
