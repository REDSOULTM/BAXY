using System.Globalization;
using System.Text.Json;
using Baxy.Providers.Windows.External;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// p9alarma2: cancel takes at as the nextRunUtc the list itself returned (an instant with its offset), read in local
/// time as the form with a date; a date and time with no offset stays local.
/// </summary>
[TestFixture]
public sealed class AlarmCancelAtInstantTests
{
    private static readonly DateTimeOffset Instant = new DateTimeOffset(
        DateTimeOffset.UtcNow.Date.AddDays(3).AddHours(11).AddMinutes(30), TimeSpan.Zero);

    private static IEnumerable<string> InstantForms()
    {
        yield return Instant.ToString("O", CultureInfo.InvariantCulture);
        yield return Instant.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        yield return Instant.ToOffset(TimeSpan.FromHours(-3)).ToString("O", CultureInfo.InvariantCulture);
        yield return Instant.ToOffset(TimeSpan.FromHours(-3)).ToString("yyyy-MM-dd'T'HH:mmzzz",
            CultureInfo.InvariantCulture);
    }

    [TestCaseSource(nameof(InstantForms))]
    public async Task AnInstantWithItsOffsetIsResolvedAtItsLocalDateAndTime(string at)
    {
        ScheduledNotificationRequest request = await FirstRequest(at);
        DateTime local = Instant.ToLocalTime().DateTime;

        Assert.Multiple(() =>
        {
            Assert.That(request.Mode, Is.EqualTo("resolve-at"));
            Assert.That(request.Date, Is.EqualTo(DateOnly.FromDateTime(local)));
            Assert.That(request.Hour, Is.EqualTo(local.Hour));
            Assert.That(request.Minute, Is.EqualTo(local.Minute));
        });
    }

    [Test]
    public async Task ADateAndTimeWithNoOffsetStaysLocal()
    {
        ScheduledNotificationRequest request = await FirstRequest("2026-12-09T11:30:00");

        Assert.Multiple(() =>
        {
            Assert.That(request.Mode, Is.EqualTo("resolve-at"));
            Assert.That(request.Date, Is.EqualTo(new DateOnly(2026, 12, 9)));
            Assert.That(request.Hour, Is.EqualTo(11));
            Assert.That(request.Minute, Is.EqualTo(30));
        });
    }

    [TestCase("el miércoles")]
    [TestCase("2026-13-40T11:30:00Z")]
    [TestCase("2026-12-09T11:30:00+25:00")]
    public async Task AnyOtherTextIsAnInvalidSelector(string at)
    {
        using TemporaryDirectory temporary = new();
        var backend = new ScriptedNotificationBackend(NoneFound);
        ExternalCapabilityReceipt receipt = await new WindowsScheduledNotificationAdapter(temporary.Path, backend)
            .InvokeAsync("schedule.alarms", Json(at), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(receipt.ErrorCode, Is.EqualTo("notification_clock_selector_invalid"));
            Assert.That(backend.Requests, Is.Empty);
        });
    }

    private static async Task<ScheduledNotificationRequest> FirstRequest(string at)
    {
        using TemporaryDirectory temporary = new();
        var backend = new ScriptedNotificationBackend(NoneFound);
        await new WindowsScheduledNotificationAdapter(temporary.Path, backend)
            .InvokeAsync("schedule.alarms", Json(at), CancellationToken.None);
        Assert.That(backend.Requests, Is.Not.Empty);
        return backend.Requests[0];
    }

    private static ExternalProcessResult NoneFound(ScheduledNotificationRequest request) => new(
        0, "{\"ok\":false,\"effectObserved\":false,\"effectBoundaryCrossed\":false,\"matchCount\":0}", string.Empty);

    private static JsonElement Json(string at) => JsonDocument.Parse(JsonSerializer.Serialize(
        new { action = "cancel", kind = "alarm", at })).RootElement.Clone();

    private sealed class TemporaryDirectory : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "baxy-p9alarma2-tests-" + Guid.NewGuid().ToString("N"));

        internal TemporaryDirectory() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
