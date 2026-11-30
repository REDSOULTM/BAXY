using Baxy.Providers.Windows.External;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// SEG16 (RVS8 A-5): la marca de FIX167B (un cuadro dibujado que nadie sabe si lo provocó el cierre) cambia con el cuadro
/// por el que se guarda la ventana, bajo el mismo cerrojo (SEG6 N-10). Se ponía fuera: un guardado probado que entraba
/// entre medias quedaba marcado como no probado. Sólo las tablas: un identificador que no es ninguna ventana.
/// </summary>
[TestFixture]
public sealed class AskedOnCloseDialogsGateTests
{
    private const int Rounds = 100_000;

    [Test]
    public void TheMarkAlwaysGoesWithTheDialogTheWindowIsKeptFor()
    {
        nint window = 0x7EEE0;
        int crossed = 0;
        using var start = new Barrier(3);
        var unproven = new Thread(() => Race(() => AskedOnCloseDialogs.AddInsideUnproven(window, 600, "unproven")));
        var proven = new Thread(() => Race(() => AskedOnCloseDialogs.AddInside(window, 600, "proven")));
        unproven.Start();
        proven.Start();
        try
        {
            for (int round = 0; round < Rounds; round++)
            {
                start.SignalAndWait(); // both go
                start.SignalAndWait(); // both done
                if (AskedOnCloseDialogs.InsideDialog(window) == "proven" == AskedOnCloseDialogs.InsideIsUnproven(window))
                    crossed++;
                AskedOnCloseDialogs.Forget(window);
            }
        }
        finally
        {
            unproven.Join();
            proven.Join();
            AskedOnCloseDialogs.Forget(window);
        }

        Assert.That(crossed, Is.Zero, $"of {Rounds} rounds, the mark went with the other dialog in {crossed}");

        void Race(Action keep)
        {
            for (int round = 0; round < Rounds; round++)
            {
                start.SignalAndWait();
                keep();
                start.SignalAndWait();
            }
        }
    }
}
