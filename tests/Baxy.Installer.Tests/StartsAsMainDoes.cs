using NUnit.Framework;

namespace Baxy.Installer.Tests;

/// <summary>
/// Review RVT4 (I3): the installer's own exe is told by its id as the installer starts, never at the registration. The
/// tests start through the very method <see cref="Program"/>'s Main starts with (<see cref="Program.Started"/>), once,
/// so every registration that does not give an installer of its own copies this test host's exe; and a start that
/// lost that telling (review RVT6, A1) fails here, not in a real installation's last step.
/// </summary>
[SetUpFixture]
internal sealed class StartsAsMainDoes
{
    [OneTimeSetUp]
    public void StartAsTheInstallerDoes() => Program.Started([]);
}
