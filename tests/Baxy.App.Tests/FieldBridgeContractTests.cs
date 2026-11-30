using Baxy.App;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// VYT1 (sesiones del 17-11, grupo 15): a request typed while a turn of the voice ran was refused as «agent_not_ready»,
/// BAXY being ready, and the view said only that it could not take it. Refused because a turn runs, it says so: the
/// view tells which request was left (the typed one, back in its box), as it tells a voice request dropped while busy.
/// </summary>
[TestFixture]
public sealed class FieldBridgeContractTests
{
    [Test]
    public void ARequestTypedWhileATurnRunsIsRefusedAsTurnInProgressNotAsNotReady()
    {
        bool taken = FieldBridgeContract.TryAcceptTurn(isReady: true, isBusy: true, "abre la calculadora",
            out string error, out int status);

        Assert.Multiple(() =>
        {
            Assert.That(taken, Is.False);
            Assert.That(error, Is.EqualTo(FieldBridgeContract.TurnInProgressError));
            Assert.That(status, Is.EqualTo(409));
        });
    }

    [Test]
    public void ARequestTypedBeforeBaxyIsReadyIsStillRefusedAsNotReady()
    {
        bool taken = FieldBridgeContract.TryAcceptTurn(isReady: false, isBusy: false, "hola", out string error,
            out int status);

        Assert.Multiple(() =>
        {
            Assert.That(taken, Is.False);
            Assert.That(error, Is.EqualTo(FieldBridgeContract.AgentNotReadyError));
            Assert.That(status, Is.EqualTo(FieldBridgeContract.AgentNotReadyStatus));
        });
    }

    [Test]
    public void ARequestWithBaxyReadyAndFreeIsTaken()
    {
        Assert.That(FieldBridgeContract.TryAcceptTurn(isReady: true, isBusy: false, "hola", out string error,
            out int status), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(error, Is.Empty);
            Assert.That(status, Is.EqualTo(200));
        });
    }

    [Test]
    public void ARequestTheTurnDidNotTakeAfterTheBridgeAcceptedItIsToldAsRefusedNeverAsAccepted()
    {
        // Between the bridge's check and the turn (BAXY waking from rest), a voice turn may take the turn first: the
        // typed request ran nothing and its answer said «accepted», so the view emptied the box and nothing was said.
        (string busyError, int busyStatus) = FieldBridgeContract.NotTaken(isReady: true, isBusy: true);
        (string readyError, int readyStatus) = FieldBridgeContract.NotTaken(isReady: false, isBusy: false);
        // I163 (RVT15 A1.3): ready and with no turn running (the engine gone right then), it is not «a turn runs».
        (string idleError, _) = FieldBridgeContract.NotTaken(isReady: true, isBusy: false);

        Assert.Multiple(() =>
        {
            Assert.That(busyError, Is.EqualTo(FieldBridgeContract.TurnInProgressError));
            Assert.That(busyStatus, Is.EqualTo(409));
            Assert.That(readyError, Is.EqualTo(FieldBridgeContract.AgentNotReadyError));
            Assert.That(readyStatus, Is.EqualTo(409));
            Assert.That(idleError, Is.EqualTo(FieldBridgeContract.AgentNotReadyError));
        });
    }
}
