using System.IO;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// PERF1 (two new lines in the owner's diagnostics\unhandled.v1.jsonl after another worker's App suites, their stacks from
/// that worktree's Baxy.App): what the App writes in its data root without a folder of its own (UnhandledFailures.Record
/// with none, the conversation log, the earlier words) resolves it from BAXY_DATA_DIR, else the profile of the Windows
/// user who runs the tests (BAXY\1). Around the whole assembly it is a folder of its own, made as FakeMind makes one (the
/// private storage takes only a direct child of LocalAppData\BAXY) and removed at the end; a test that sets its own gives
/// this one back. PERF2 (RVS13 A2): and the minds' traces (MindSidecarClient.TraceDirectory, LocalAppData\BAXY\renew
/// otherwise: each mind's stderr, and ForgetFiles deletes there) go in it too. RVS13 A8: the folder is left in
/// LocalAppData\BAXY when a run is cut or a test left a file open, as FakeMind's are.
/// </summary>
[SetUpFixture]
public sealed class TestDataRootSetUp
{
    private const string Variable = "BAXY_DATA_DIR";
    private string? _before;
    private string? _traceBefore;
    private string _folder = "";

    [OneTimeSetUp]
    public void InATemporaryFolder()
    {
        _before = Environment.GetEnvironmentVariable(Variable);
        _folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BAXY",
            "apptest-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable(Variable, _folder);
        _traceBefore = Environment.GetEnvironmentVariable(MindSidecarClient.TraceDirectoryEnvironmentVariable);
        Environment.SetEnvironmentVariable(MindSidecarClient.TraceDirectoryEnvironmentVariable, Path.Combine(_folder, "renew"));
    }

    [OneTimeTearDown]
    public void AsItWas()
    {
        Environment.SetEnvironmentVariable(Variable, _before);
        Environment.SetEnvironmentVariable(MindSidecarClient.TraceDirectoryEnvironmentVariable, _traceBefore);
        try
        {
            if (Directory.Exists(_folder))
            {
                Directory.Delete(_folder, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A file a test left open stays in the folder of the tests.
        }
    }
}
