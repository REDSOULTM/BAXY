using Baxy.Providers.Windows.Filesystem;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

// FILE3 (RVQ15 A5): the form a path to make says, read as Windows reads it (PersonFolders.NameWithoutFolder): the one
// name it comes to, or null when it says a folder (or says nothing a name could be). Form only: no folder is looked at.
[TestFixture]
public sealed class PersonFoldersTests
{
    [TestCase("x.txt", "x.txt")]
    [TestCase("  x.txt  ", "x.txt")]
    [TestCase("./x.txt", "x.txt")]
    [TestCase(".\\x.txt", "x.txt")]
    [TestCase(".\\.\\x.txt", "x.txt")]
    [TestCase("x.txt/", "x.txt")]
    [TestCase("x.txt\\", "x.txt")]
    [TestCase("x.txt\\.", "x.txt")]
    [TestCase("x.txt/./", "x.txt")]
    [TestCase("sub\\..\\x.txt", "x.txt")]
    [TestCase("a/b/../../x.txt", "x.txt")]
    [TestCase("a/../b/../x.txt", "x.txt")]
    [TestCase(".\\.\\sub/../x.txt", "x.txt")]
    [TestCase("Documentos\\..\\x.txt", "x.txt")]
    [TestCase("Proyectos/", "Proyectos")]
    [TestCase("sub\\..\\home\\..\\x.txt", "x.txt")]
    [TestCase("mi carpeta.txt", "mi carpeta.txt")]
    public void APathThatComesToOneNameIsThatName(string path, string name) =>
        Assert.That(PersonFolders.NameWithoutFolder(path), Is.EqualTo(name));

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    [TestCase(".")]
    [TestCase("..")]
    [TestCase("./")]
    [TestCase("..\\x.txt")]
    [TestCase("../x.txt")]
    [TestCase("sub\\..\\..\\x.txt")]
    [TestCase("a/..")]
    [TestCase("sub/x.txt")]
    [TestCase("sub\\x.txt")]
    [TestCase("./sub/x.txt")]
    [TestCase("sub\\sub2\\..\\x.txt")]
    [TestCase("Documentos/x.txt")]
    [TestCase("Documents\\x.txt")]
    [TestCase("Documentos")]
    [TestCase("Documentos/")]
    [TestCase("~")]
    [TestCase("~/x.txt")]
    [TestCase("~\\x.txt")]
    [TestCase("%USERPROFILE%\\x.txt")]
    [TestCase("home")]
    [TestCase("home/x.txt")]
    [TestCase("home\\sub\\..\\x.txt")]
    [TestCase("C:\\x.txt")]
    [TestCase("C:/x.txt")]
    [TestCase("\\x.txt")]
    [TestCase("/x.txt")]
    [TestCase("\\\\servidor\\recurso\\x.txt")]
    public void APathThatSaysAFolderOrNoNameIsNoNameAlone(string? path)
    {
        Assert.Multiple(() =>
        {
            Assert.That(PersonFolders.NameWithoutFolder(path), Is.Null);
            Assert.That(PersonFolders.NamesNoFolder(path), Is.False);
        });
    }

    // FILE3 (RVQ15 A7): out of the home folder is for the tool to say (path_outside_folder), not a name alone.
    [TestCase("home\\..\\x.txt")]
    [TestCase("home/../x.txt")]
    [TestCase("~/../x.txt")]
    [TestCase("%USERPROFILE%\\sub\\..\\..\\x.txt")]
    [TestCase("HOME\\..\\x.txt")]
    public void APathThatLeavesTheHomeFolderIsNoNameAlone(string path) =>
        Assert.That(PersonFolders.NameWithoutFolder(path), Is.Null);
}
