using System.Text.Json;
using Baxy.Core.Operations;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.Infrastructure;
using Baxy.Providers.Windows.SystemStatus;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// Holdout v4 (falsedad): «69 % de CPU» was said where the reading was 0.69 %. The readings of the PC go with their unit
/// written beside the number, as a person reads them in Spanish.
/// </summary>
[TestFixture]
public sealed class ReadingUnitsTests
{
    [TestCase(0.6923, "0,69 %")]
    [TestCase(69, "69 %")]
    [TestCase(12.345, "12,35 %")]
    [TestCase(100, "100 %")]
    [TestCase(0, "0 %")]
    [TestCase(0.001, "menos de 0,01 %")]
    public void APercentageIsWrittenOnItsOwnScaleWithItsUnit(double percent, string written) =>
        Assert.That(ReadingUnits.Percent(percent), Is.EqualTo(written));

    [TestCase(512d, "512 bytes")]
    [TestCase(1536d, "1,5 KB")]
    [TestCase(34_037_329_920d, "31,7 GB")]
    [TestCase(2_199_023_255_552d, "2 TB")]
    public void ASizeIsWrittenInTheLargestUnitOf1024ItReaches(double bytes, string written) =>
        Assert.That(ReadingUnits.Size(bytes), Is.EqualTo(written));

    // ING6: with the language in English a reading is written as a person reads it in English: a decimal point.
    [TestCase(0.6923, "0.69 %")]
    [TestCase(69, "69 %")]
    [TestCase(12.345, "12.35 %")]
    [TestCase(0, "0 %")]
    [TestCase(0.001, "less than 0.01 %")]
    public void InEnglishAPercentageIsWrittenWithADecimalPoint(double percent, string written)
    {
        ModelLanguage.Use(Baxy.Contracts.ProtocolLanguages.English);
        try
        {
            Assert.That(ReadingUnits.Percent(percent), Is.EqualTo(written));
        }
        finally
        {
            ModelLanguage.Use(null);
        }
    }

    [TestCase(512d, "512 bytes")]
    [TestCase(1536d, "1.5 KB")]
    [TestCase(34_037_329_920d, "31.7 GB")]
    [TestCase(2_199_023_255_552d, "2 TB")]
    public void InEnglishASizeIsWrittenWithADecimalPoint(double bytes, string written)
    {
        ModelLanguage.Use(Baxy.Contracts.ProtocolLanguages.English);
        try
        {
            Assert.That(ReadingUnits.Size(bytes), Is.EqualTo(written));
        }
        finally
        {
            ModelLanguage.Use(null);
        }
    }

    [Test]
    public async Task TheStatusOfThePcSaysEachReadingWithItsUnit()
    {
        var handler = new SystemStatusHandler(new FixedSystem(), new NoGpu(), new NoSecurity());

        OperationOutcome outcome = await handler.ExecuteAsync(
            new OperationInvocation("r", "m", "i", JsonDocument.Parse("{\"scope\":\"summary\"}").RootElement),
            CancellationToken.None);

        Assert.That(outcome.Succeeded, Is.True, outcome.ErrorCode);
        JsonElement result = outcome.Result!.Value;
        Assert.Multiple(() =>
        {
            Assert.That(result.GetProperty("cpu").GetProperty("usagePercent").GetDouble(), Is.EqualTo(0.6923));
            Assert.That(result.GetProperty("cpu").GetProperty("usage").GetString(), Is.EqualTo("0,69 %"));
            JsonElement memory = result.GetProperty("memory");
            Assert.That(memory.GetProperty("total").GetString(), Is.EqualTo("32 GB"));
            Assert.That(memory.GetProperty("available").GetString(), Is.EqualTo("8 GB"));
            Assert.That(memory.GetProperty("inUse").GetString(), Is.EqualTo("24 GB"));
            Assert.That(memory.GetProperty("inUseShare").GetString(), Is.EqualTo("75 %"));
            Assert.That(memory.GetProperty("availableShare").GetString(), Is.EqualTo("25 %"));
            JsonElement disk = result.GetProperty("disk");
            Assert.That(disk.GetProperty("total").GetString(), Is.EqualTo("1 TB"));
            Assert.That(disk.GetProperty("available").GetString(), Is.EqualTo("256 GB"));
            Assert.That(disk.GetProperty("inUseShare").GetString(), Is.EqualTo("75 %"));
            Assert.That(disk.GetProperty("availableShare").GetString(), Is.EqualTo("25 %"));
            Assert.That(result.GetProperty("battery").GetProperty("charge").GetString(), Is.EqualTo("85 %"));
        });
    }

    // RVL36 V-A2 (VYT5, availableShare): a share of a whole is written as any percentage, rounded to two decimals; one
    // above zero that rounds to it says so; in English with a decimal point.
    [TestCase(1d, 1_000_000d, "menos de 0,01 %", "less than 0.01 %")]
    [TestCase(0d, 100d, "0 %", "0 %")]
    [TestCase(1d, 3d, "33,33 %", "33.33 %")]
    [TestCase(2d, 3d, "66,67 %", "66.67 %")]
    [TestCase(3_221_225_472d, 512_105_017_344d, "0,63 %", "0.63 %")]
    public void AShareOfAWholeIsWrittenAsAPercentageInBothLanguages(double part, double whole, string spanish, string english)
    {
        Assert.That(ReadingUnits.Share(part, whole), Is.EqualTo(spanish));
        ModelLanguage.Use(Baxy.Contracts.ProtocolLanguages.English);
        try
        {
            Assert.That(ReadingUnits.Share(part, whole), Is.EqualTo(english));
        }
        finally
        {
            ModelLanguage.Use(null);
        }
    }

    // RVL36 V-A2: the free share goes right after the share in use in the memory and the disk (the order the bench of
    // VYT5 read), «0 %» with nothing free and under 1 % on a full disk, and in English with a decimal point.
    [TestCase(false, "0 %", "100 %", "0,63 %", "99,37 %")]
    [TestCase(true, "0 %", "100 %", "0.63 %", "99.37 %")]
    public async Task TheFreeShareFollowsTheShareInUseEvenWithNothingFreeOrAFullDisk(
        bool english, string memoryFree, string memoryInUse, string diskFree, string diskInUse)
    {
        var handler = new SystemStatusHandler(new FullSystem(), new NoGpu(), new NoSecurity());
        if (english)
        {
            ModelLanguage.Use(Baxy.Contracts.ProtocolLanguages.English);
        }

        try
        {
            OperationOutcome outcome = await handler.ExecuteAsync(
                new OperationInvocation("r", "m", "i", JsonDocument.Parse("{\"scope\":\"summary\"}").RootElement),
                CancellationToken.None);

            Assert.That(outcome.Succeeded, Is.True, outcome.ErrorCode);
            JsonElement result = outcome.Result!.Value;
            JsonElement memory = result.GetProperty("memory");
            JsonElement disk = result.GetProperty("disk");
            Assert.Multiple(() =>
            {
                Assert.That(memory.GetProperty("availableShare").GetString(), Is.EqualTo(memoryFree));
                Assert.That(memory.GetProperty("inUseShare").GetString(), Is.EqualTo(memoryInUse));
                Assert.That(disk.GetProperty("availableShare").GetString(), Is.EqualTo(diskFree));
                Assert.That(disk.GetProperty("inUseShare").GetString(), Is.EqualTo(diskInUse));
                foreach (JsonElement reading in new[] { memory, disk })
                {
                    List<string> names = [.. reading.EnumerateObject().Select(property => property.Name)];
                    Assert.That(names.IndexOf("availableShare"), Is.EqualTo(names.IndexOf("inUseShare") + 1),
                        string.Join(", ", names));
                }
            });
        }
        finally
        {
            ModelLanguage.Use(null);
        }
    }

    [Test]
    public async Task AProcessSaysItsShareOfTheCpuAndItsMemoryWithTheirUnits()
    {
        var handler = new ProcessListHandler(new FixedProcesses());

        OperationOutcome outcome = await handler.ExecuteAsync(
            new OperationInvocation("r", "m", "i", JsonDocument.Parse("{\"sort\":\"cpu\",\"limit\":1}").RootElement),
            CancellationToken.None);

        Assert.That(outcome.Succeeded, Is.True, outcome.ErrorCode);
        JsonElement process = outcome.Result!.Value.GetProperty("processes")[0];
        Assert.Multiple(() =>
        {
            Assert.That(process.GetProperty("cpuUsagePercent").GetDouble(), Is.EqualTo(0.69));
            Assert.That(process.GetProperty("cpuUsage").GetString(), Is.EqualTo("0,69 %"));
            Assert.That(process.GetProperty("workingSet").GetString(), Is.EqualTo("150 MB"));
        });
    }

    private const ulong GiB = 1024UL * 1024 * 1024;

    private sealed class FixedSystem : ISystemStatusProvider
    {
        public ValueTask<SystemStatusSnapshot> GetStatusAsync(SystemStatusScope scope, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new SystemStatusSnapshot(
                scope.HasFlag(SystemStatusScope.Cpu) ? new CpuStatus(0.6923, 16, "CPU", 8) : null,
                scope.HasFlag(SystemStatusScope.Memory) ? new MemoryStatus(32 * GiB, 8 * GiB) : null,
                scope.HasFlag(SystemStatusScope.SystemDisk) ? new SystemDiskStatus(1024L * (long)GiB, 256L * (long)GiB) : null,
                scope.HasFlag(SystemStatusScope.Battery) ? new BatteryStatus(true, 85, false, true) : null,
                scope.HasFlag(SystemStatusScope.OperatingSystem)
                    ? new OperatingSystemStatus(10, 0, 26100, "x64", true, "Windows 11") : null,
                scope.HasFlag(SystemStatusScope.Uptime) ? 3_600 : null,
                []));
    }

    // RVL36 V-A2: nothing of the memory free and a system drive almost full (3 GB of 476,9 GB: 0,63 % free).
    private sealed class FullSystem : ISystemStatusProvider
    {
        public ValueTask<SystemStatusSnapshot> GetStatusAsync(SystemStatusScope scope, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new SystemStatusSnapshot(
                scope.HasFlag(SystemStatusScope.Cpu) ? new CpuStatus(0.6923, 16, "CPU", 8) : null,
                scope.HasFlag(SystemStatusScope.Memory) ? new MemoryStatus(16 * GiB, 0) : null,
                scope.HasFlag(SystemStatusScope.SystemDisk) ? new SystemDiskStatus(512_105_017_344L, 3_221_225_472L) : null,
                scope.HasFlag(SystemStatusScope.Battery) ? new BatteryStatus(true, 85, false, true) : null,
                scope.HasFlag(SystemStatusScope.OperatingSystem)
                    ? new OperatingSystemStatus(10, 0, 26100, "x64", true, "Windows 11") : null,
                scope.HasFlag(SystemStatusScope.Uptime) ? 3_600 : null,
                []));
    }

    private sealed class FixedProcesses : IProcessStatusProvider
    {
        public ValueTask<ProcessStatusSnapshot> GetProcessesAsync(
            ProcessStatusSort sort, int limit, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new ProcessStatusSnapshot(
                40, [new ProcessStatusEntry(4242, 638_000_000_000_000_000, "steam", 150L * 1024 * 1024, 69.3, 0.69, 1.0)], 16));
    }

    private sealed class NoGpu : IGpuStatusProvider
    {
        public ValueTask<GpuStatusSnapshot> GetStatusAsync(GpuStatusScope scope, CancellationToken cancellationToken) =>
            throw new AssertionException("the GPU is not read for this scope");
    }

    private sealed class NoSecurity : ISecurityStatusProvider
    {
        public ValueTask<SecurityStatusReading> ReadAsync(string scope, CancellationToken cancellationToken) =>
            throw new AssertionException("security is not read for this scope");
    }
}
