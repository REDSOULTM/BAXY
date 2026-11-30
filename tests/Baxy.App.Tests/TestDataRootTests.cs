using System.IO;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>PERF1: the App's tests never write in the profile of the Windows user who runs them (TestDataRootSetUp).</summary>
[TestFixture]
public sealed class TestDataRootTests
{
    [Test]
    public void WhatTheAppWritesWithoutAFolderOfItsOwnGoesToAFolderOfTheTests()
    {
        // Only where it resolves: nothing is created or written here.
        string root = Path.GetFullPath(MemoryOperationProtector.DataRootPath());
        string profile = Path.GetFullPath(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BAXY", "1"));
        Assert.That(root, Is.Not.EqualTo(profile).IgnoreCase, "UnhandledFailures.Record with no folder writes here");
        Assert.That(Path.GetFileName(root), Does.StartWith("apptest-"), "a folder of the tests, as FakeMind's");
    }

    [Test]
    public void TheMindsTracesGoToTheFolderOfTheTests()
    {
        // PERF2 (RVS13 A2): each mind's stderr is written there, and ForgetFiles deletes there.
        string traces = Path.GetFullPath(MindSidecarClient.TraceDirectory());
        string renew = Path.GetFullPath(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BAXY", "renew"));
        Assert.That(traces, Is.Not.EqualTo(renew).IgnoreCase);
        Assert.That(traces, Does.StartWith(Path.GetFullPath(MemoryOperationProtector.DataRootPath())).IgnoreCase);
    }
}
