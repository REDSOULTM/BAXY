using System.Text.Json;
using Baxy.Contracts;
using Baxy.Kernel.Operations;
using NUnit.Framework;

namespace Baxy.Kernel.Tests;

/// <summary>
/// Estabilización, encargo C: the places of an application with an address of their own are one data file
/// (src/baxy_mind/data/app_places.v1.json), read here and held to the file's own examples. The kernel takes a place only by a name the data declare (app.open's schema) and composes its
/// address only from the application's own entry; nothing else is ever opened.
/// </summary>
[TestFixture]
public sealed class ApplicationPlacesTests
{
    private static JsonDocument Data()
    {
        using Stream stream = typeof(ApplicationPlaces).Assembly.GetManifestResourceStream("Baxy.Kernel.AppPlaces.json")!;
        return JsonDocument.Parse(stream);
    }

    // Uso real 2026-10-21: a game's page named by its title written as an address (Epic's …/store/p/rocket-league).
    [TestCase("Fortnite", "fortnite")]
    [TestCase("Rocket League", "rocket-league")]
    [TestCase("Grand Theft Auto V", "grand-theft-auto-v")]
    [TestCase("  Pokémon: Edición   Ñandú!! ", "pokemon-edicion-nandu")]
    [TestCase("?!", "")]
    public void AGamesTitleBecomesItsAddressSlug(string title, string slug)
    {
        Assert.That(ApplicationPlaces.Slug(title), Is.EqualTo(slug));
    }

    // APPB15C (RVAPPB15 m1): the mind compares a page's address with what a reading shows by the runs Slug keeps
    // (answer_check._holds_value, tests/test_place_unseen.py); both are held to one table, so a change of Slug fails here
    // until the table is written again and the Python test then tells whether the rule still follows it.
    [Test]
    public void EveryTitleOfTheSharedTableBecomesItsAddress()
    {
        string table = Path.Combine(RepositoryRoot(), "tests", "fixtures", "place_slugs.v1.json");
        using JsonDocument data = JsonDocument.Parse(File.ReadAllText(table));
        JsonElement[] titles = [.. data.RootElement.GetProperty("titles").EnumerateArray()];
        Assert.That(titles, Is.Not.Empty);
        Assert.Multiple(() =>
        {
            foreach (JsonElement row in titles)
            {
                string title = row.GetProperty("title").GetString() ?? string.Empty;
                Assert.That(ApplicationPlaces.Slug(title), Is.EqualTo(row.GetProperty("slug").GetString()), title);
            }
        });
    }

    private static string RepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "tests", "fixtures", "place_slugs.v1.json")))
                return directory.FullName;
        }

        throw new DirectoryNotFoundException("The repository root was not found above the test's folder.");
    }

    [Test]
    public void EveryExampleOfTheDataComposesItsAddress()
    {
        using JsonDocument data = Data();
        JsonElement[] examples = [.. data.RootElement.GetProperty("examples").EnumerateArray()];
        Assert.That(examples, Is.Not.Empty);
        Assert.Multiple(() =>
        {
            foreach (JsonElement example in examples)
            {
                string? value = example.TryGetProperty("value", out JsonElement said) ? said.GetString() : null;
                Assert.That(
                    ApplicationPlaces.Address(
                        example.GetProperty("application").GetString(), example.GetProperty("place").GetString(), value),
                    Is.EqualTo(example.GetProperty("address").GetString()),
                    example.GetProperty("goal").GetString());
            }
        });
    }

    [TestCase("steam", "library", null, "steam://open/games")]
    [TestCase("Spotify", "results", "Los Bunkers", "spotify:search:Los%20Bunkers")]
    // A place of another application, a place undeclared, a slot left empty or filled where there is none, a game that is
    // no number, a text with control characters: no address.
    [TestCase("Steam", "home", null, null)]
    // A place the data name without an address (Spotify's «Tu biblioteca», measured: no protocol reaches it).
    [TestCase("Spotify", "library", null, null)]
    [TestCase("Paint", "library", null, null)]
    [TestCase("Steam", "results", null, null)]
    [TestCase("Steam", "library", "x", null)]
    [TestCase("Steam", "game", "cuphead", null)]
    [TestCase("Steam", "results", "a\nb", null)]
    public void OnlyWhatTheDataDeclareHasAnAddress(string application, string place, string? value, string? address) =>
        Assert.That(ApplicationPlaces.Address(application, place, value), Is.EqualTo(address));

    // Banco de uso 2026-11-03 (U33): a place may declare its page on the web («web»), filled with the same value as its
    // address; one that declares none has none.
    [TestCase("Steam", "game", "413150", "https://store.steampowered.com/app/413150")]
    [TestCase("Steam", "results", "granja", "https://store.steampowered.com/search/?term=granja")]
    [TestCase("Epic Games Launcher", "game", "Rocket League", null)]
    [TestCase("Steam", "library", null, null)]
    [TestCase("Steam", "game", "granja", null)]
    public void APlaceOnTheWebIsItsDeclaredPageFilledLikeItsAddress(
        string application, string place, string? value, string? web) =>
        Assert.That(ApplicationPlaces.WebAddress(application, place, value), Is.EqualTo(web));

    [TestCase("""{"applications":{"A":{"schemes":["a"],"places":{"p":{"address":"a://x","web":"http://x"}}}}}""")]
    [TestCase("""{"applications":{"A":{"schemes":["a"],"places":{"p":{"address":"a://{query}","web":"https://x/{game}"}}}}}""")]
    public void AWebPageThatIsNotHttpsOrTakesAnotherSlotIsRefused(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        Assert.Throws<InvalidDataException>(() => ApplicationPlaces.Read(document));
    }

    // Encargo 80: a read an application's data offer is told beside its opening, so it may only ever read.
    [Test]
    public void TheReadAnApplicationDeclaresIsAnOperationThatOnlyReads()
    {
        ApplicationPlaces.ApplicationRead? read = ApplicationPlaces.ReadOf("Settings");

        Assert.Multiple(() =>
        {
            Assert.That(read, Is.Not.Null);
            Assert.That(ProductCatalog.TryGet(read!.Operation, out ProductOperationDescriptor? descriptor), Is.True);
            Assert.That(descriptor!.Risk, Is.EqualTo(OperationRisks.ReadOnly));
            Assert.That(ApplicationPlaces.ReadOf("Configuración"), Is.SameAs(read));
            Assert.That(ApplicationPlaces.ReadOf("Steam"), Is.Null);
        });
    }

    [TestCase("""{"applications":{"A":{"schemes":["a"],"places":{},"read":{"operation":"x.y"}}}}""")]
    [TestCase("""{"applications":{"A":{"schemes":["a"],"places":{},"read":{"operation":" ","arguments":{},"tells":"t"}}}}""")]
    public void AReadWithoutItsCallOrWhatItTellsIsRefused(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        Assert.That(() => ApplicationPlaces.Read(document), Throws.Exception);
    }

    [Test]
    public void ASearchedTextIsEscapedIntoItsSlotAndNeverLeavesIt()
    {
        string? address = ApplicationPlaces.Address("Steam", "results", "x&appid=1/../?#");
        Assert.That(address, Does.StartWith("steam://openurl/https://store.steampowered.com/search/?term=x%26appid%3D1%2F.."));
    }

    // The kernel itself refuses an address whose scheme its application does not declare, or with an unknown slot: the
    // data are refused whole, never half read.
    [TestCase("""{"applications":{"A":{"schemes":["a"],"places":{"p":{"address":"b://x"}}}}}""")]
    [TestCase("""{"applications":{"A":{"schemes":["a"],"places":{"p":{"address":"a://{other}"}}}}}""")]
    [TestCase("""{"applications":{"A":{"schemes":["a"],"places":{"p":{"address":"a://{query}/{game}"}}}}}""")]
    public void DataWithAnUndeclaredSchemeOrSlotIsRefused(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        Assert.Throws<InvalidDataException>(() => ApplicationPlaces.Read(document));
    }

    // BAXY Renew al máximo (F019, E015): what a look read by OCR in Steam's window in the practice runs (the account's
    // own lines left out). The library's home («Página principal», told «la página principal de Steam» by the model)
    // and its filter are the library's; the address in the client's bar is the store's, in the store's front page, a
    // game's page or its search (an OCR that broke the address's dots included); the sign-in, or nothing read, is no
    // place; the texts of two places in one look say none.
    [TestCase("Steam", "library", "Página principal",
        "O Steam Ver Amigos Juegos Ayuda", "TIENDA BIBLIOTECA COMUNIDAD", "Página principal", "Novedades", "Hoy",
        "Juegos y Software", "Agregar un producto", "Descargas completadas", "Amigos y chat")]
    [TestCase("Steam", "library", "Instalado localmente",
        "TIENDA | BIBLIOTECA", "Pagina  princ.", "Instalado localmente (34) v", "ORDENAR POR Tamaño en disco v")]
    [TestCase("steam", "library", "Añadir estantería", "G) Añadir estanteria", "Jugados recientemente v")]
    [TestCase("Steam", "store", "store.steampowered.com",
        "TIENDA", "BIBLIOTECA COMUNIDAD", "https://store.steampowered.com/",
        "Explorar v Recomendaciones v Categorías v Formas de jugar v", "Destacados y recomendados")]
    [TestCase("Steam", "store", "store.steampowered.com",
        "COMUNIDAD", "https:,'/store_steampoweredcom/app/782330/DOOM_EternaI/", "ORDENAR POR Relevancia")]
    [TestCase("Steam", "community", "steamcommunity.com", "https://steamcommunity.com/", "Debates")]
    [TestCase("Steam", null, null, "Steam", "Iniciar sesión", "Agregar un producto", "Amigos y chat")]
    [TestCase("Steam", null, null)]
    [TestCase("Steam", null, null, "Página principal", "https://store.steampowered.com/")]
    // Práctica e2e E014 («abre la configuración de sonido», notebook, 2026-10-25): Settings at Sistema › Sonido, as its
    // first look read it in every c3 run (32 looks, the line only there); its «Propiedades» of a microphone, under the
    // same breadcrumb, and Sistema's own page, which lists «Sonido» among its entries, are not the place.
    [TestCase("Configuración", "sound", "Elegir dónde reproducir el sonido",
        "Sistema", "Sonido", "Salida", "Elegir dónde reproducir el sonido", "Es posible que las aplicaciones tengan su propia configuración", "Volumen")]
    [TestCase("configuracion", "sound", "Elegir dónde reproducir el sonido", "O Elegir donde reproducir el sonido")]
    [TestCase("Configuración", null, null, "Sistema", "Sonido", "Propiedades", "Cambiar nombre", "Formato")]
    [TestCase("Configuración", null, null, "Sistema", "Pantalla", "Sonido", "Notificaciones", "Concentración")]
    [TestCase("Spotify", null, null, "Página principal", "Instalado localmente")]
    [TestCase("Paint", null, null, "Página principal")]
    [TestCase(null, null, null, "Página principal")]
    public void ALookSaysThePlaceOnlyThatPlaceShows(
        string? application, string? place, string? shown, params string[] seen)
    {
        ApplicationPlaces.ShownPlace? found = ApplicationPlaces.PlaceShown(application, seen);
        Assert.That((found?.Place, found?.Shown), Is.EqualTo((place, shown)));
    }

    // Two names of one application, as the data compare them: case and accents left out; none is the same as nothing.
    [TestCase("Configuración", "configuracion", true)]
    [TestCase("Steam", "STEAM", true)]
    [TestCase("Configuración", "Configuración del sistema", false)]
    [TestCase(null, "Steam", false)]
    [TestCase(null, null, false)]
    public void TwoNamesAreTheSameApplicationAsTheDataCompareThem(string? one, string? other, bool same) =>
        Assert.That(ApplicationPlaces.SameApplication(one, other), Is.EqualTo(same));

    // Ajuste c3 (e2e de la VM, Windows en inglés, E014 «abre la configuración de sonido», 3 de 4 corridas): the model wrote
    // {"appId":"Settings","place":"sound"}, the name the Start catalog gives the application there, and the data knew it
    // only as «Configuración»: no place of it had an address, and the App sent the call to «Configuración», which that
    // Windows does not list (app_not_found). The other Start name the data declare is the same application, with the same
    // places, and nothing else.
    [Test]
    public void TheOtherStartNameOfAnApplicationHasItsPlaces()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ApplicationPlaces.Address("Settings", "sound", null), Is.EqualTo("ms-settings:sound"));
            Assert.That(ApplicationPlaces.PlacesOf("settings").Select(place => place.Place),
                Is.EqualTo(ApplicationPlaces.PlacesOf("Configuración").Select(place => place.Place)));
            Assert.That(ApplicationPlaces.SameApplication("Settings", "Configuración"), Is.True);
            Assert.That(ApplicationPlaces.SameApplication("Settings", "Steam"), Is.False);
            Assert.That(ApplicationPlaces.Address("Settings app", "sound", null), Is.Null);
            // The application is told by the name the data give it first, as before.
            Assert.That(ApplicationPlaces.ApplicationsWith("sound"), Is.EqualTo(new[] { "Configuración" }));
        });
    }

    // Another Start name blank, or already another application's name, is refused whole.
    [TestCase("""{"applications":{"A":{"schemes":["a"],"names":[" "],"places":{"p":{"address":"a://x"}}}}}""")]
    [TestCase("""{"applications":{"A":{"schemes":["a"],"names":["b"],"places":{}},"B":{"schemes":["b"],"places":{}}}}""")]
    public void AnOtherNameBlankOrTakenIsRefused(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        Assert.Throws<InvalidDataException>(() => ApplicationPlaces.Read(document));
    }

    // What a place shows is text long enough to tell it by, never an empty list: refused whole.
    [TestCase("""{"applications":{"A":{"schemes":["a"],"places":{"p":{"address":"a://x","shows":[]}}}}}""")]
    [TestCase("""{"applications":{"A":{"schemes":["a"],"places":{"p":{"address":"a://x","shows":["Inicio"," . "]}}}}}""")]
    [TestCase("""{"applications":{"A":{"schemes":["a"],"places":{"p":{"address":"a://x","shows":["Home!"]}}}}}""")]
    public void AShownTextTooShortIsRefused(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        Assert.Throws<InvalidDataException>(() => ApplicationPlaces.Read(document));
    }

    // app.open takes a place only by a name the data declare: anything else is invalid arguments for the kernel, in
    // every confirmation mode (the schema is checked before the policy).
    [TestCase("""{"appId":"Steam"}""", true)]
    [TestCase("""{"appId":"Steam","place":"library"}""", true)]
    [TestCase("""{"appId":"Steam","place":"results","placeValue":"Cuphead"}""", true)]
    [TestCase("""{"appId":"Steam","place":"steam://open/console"}""", false)]
    [TestCase("""{"appId":"Steam","place":"console"}""", false)]
    [TestCase("""{"appId":"Steam","place":"library","placeValue":" "}""", false)]
    public void AppOpenTakesOnlyADeclaredPlace(string json, bool valid)
    {
        ProductOperationDescriptor descriptor = ProductCatalog.GetRequired("app.open");
        using JsonDocument arguments = JsonDocument.Parse(json);
        Assert.That(OperationArgumentValidator.IsValid(arguments.RootElement, descriptor.ArgumentsSchema), Is.EqualTo(valid));
    }

    // Encargo imp-steam: a game catalog's acts are its application's own addresses with the game's number, and the
    // names of the control of its own dialog that confirms them; nothing that is not a catalog number fills the slot.
    [TestCase("steam", "install", "40800", "steam://install/40800", "Instalar|Install")]
    [TestCase("steam", "uninstall", "40800", "steam://uninstall/40800", "Desinstalar|Uninstall")]
    [TestCase("steam", "launch", "268910", "steam://rungameid/268910", "Jugar|Play")]
    [TestCase("steam", "install", "super meat boy", null, null)]
    [TestCase("steam", "install", "40800/../console", null, null)]
    [TestCase("steam", "console", "40800", null, null)]
    [TestCase("epic", "install", "40800", null, null)]
    public void AGameActIsTheDataAddressWithItsConfirmingNames(
        string catalog, string act, string game, string? address, string? confirm)
    {
        ApplicationPlaces.GameAct? declared = ApplicationPlaces.GameActOf(catalog, act, game);
        Assert.Multiple(() =>
        {
            Assert.That(declared?.Address, Is.EqualTo(address));
            Assert.That(declared is null ? null : string.Join('|', declared.Confirm), Is.EqualTo(confirm));
        });
    }

    // APP2 (grupo 9): a Start entry a game store made is its launch address; the data give back its catalog and number.
    // Another act's address, a slot that is not a number, another scheme or a blank address give none.
    [TestCase("steam://rungameid/268910", "steam", "268910")]
    [TestCase("STEAM://rungameid/40800", "steam", "40800")]
    [TestCase("steam://install/40800", null, null)]
    [TestCase("steam://rungameid/", null, null)]
    [TestCase("steam://rungameid/40800/../console", null, null)]
    [TestCase("http://support.example/", null, null)]
    [TestCase(@"C:\Juegos\juego.exe", null, null)]
    [TestCase(" ", null, null)]
    public void AGameLaunchAddressGivesBackItsCatalogAndNumber(string address, string? catalog, string? game)
    {
        (string Catalog, string Game)? found = ApplicationPlaces.GameOfAddress(address, "launch");
        Assert.That((found?.Catalog, found?.Game), Is.EqualTo((catalog, game)));
    }

    // The store's title search sends the title alone, escaped into its slot; a blank or control-character title sends nothing.
    [Test]
    public void ATitleSearchSendsTheTitleAloneEscaped()
    {
        ApplicationPlaces.TitleSearch? search = ApplicationPlaces.TitleSearchOf("steam", " Super Meat Boy&cc=XX ");
        Assert.Multiple(() =>
        {
            Assert.That(search?.Address, Does.StartWith("https://store.steampowered.com/api/storesearch/?term=Super%20Meat%20Boy%26cc%3DXX&"));
            Assert.That((search?.List, search?.Id, search?.Name), Is.EqualTo(("items", "id", "name")));
            Assert.That(ApplicationPlaces.TitleSearchOf("steam", " "), Is.Null);
            Assert.That(ApplicationPlaces.TitleSearchOf("steam", "a\u0007b"), Is.Null);
            Assert.That(ApplicationPlaces.TitleSearchOf("spotify", "Los Bunkers"), Is.Null);
        });
    }

    // An act with a scheme its application does not declare or without the game's slot, a confirming name left blank, an
    // act or a title search of an application with no game catalog, a title search that is not https: refused whole.
    [TestCase("""{"applications":{"A":{"schemes":["a"],"gameCatalog":"a","places":{},"acts":{"x":{"address":"b://{game}"}}}}}""")]
    [TestCase("""{"applications":{"A":{"schemes":["a"],"gameCatalog":"a","places":{},"acts":{"x":{"address":"a://run"}}}}}""")]
    [TestCase("""{"applications":{"A":{"schemes":["a"],"gameCatalog":"a","places":{},"acts":{"x":{"address":"a://{game}","confirm":[" "]}}}}}""")]
    [TestCase("""{"applications":{"A":{"schemes":["a"],"places":{},"acts":{"x":{"address":"a://{game}"}}}}}""")]
    [TestCase("""{"applications":{"A":{"schemes":["a"],"gameCatalog":"a","places":{},"titles":{"address":"http://s/?q={title}","list":"l","id":"i","name":"n"}}}}""")]
    [TestCase("""{"applications":{"A":{"schemes":["a"],"gameCatalog":"a","places":{},"titles":{"address":"https://s/?q=x","list":"l","id":"i","name":"n"}}}}""")]
    public void DataWithAWrongActOrTitleSearchIsRefused(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        Assert.Throws<InvalidDataException>(() => ApplicationPlaces.Read(document));
    }

    // No act is a place app.open takes: the dialog of an install or an uninstall opens only by its typed operation.
    [TestCase("""{"appId":"Steam","place":"install","placeValue":"40800"}""")]
    [TestCase("""{"appId":"Steam","place":"uninstall","placeValue":"40800"}""")]
    [TestCase("""{"appId":"Steam","place":"launch","placeValue":"40800"}""")]
    public void NoActIsAPlaceOfAppOpen(string json)
    {
        ProductOperationDescriptor descriptor = ProductCatalog.GetRequired("app.open");
        using JsonDocument arguments = JsonDocument.Parse(json);
        Assert.That(OperationArgumentValidator.IsValid(arguments.RootElement, descriptor.ArgumentsSchema), Is.False);
    }

    [Test]
    public void ThePlaceNamesAreTheDataOnesSortedAndDistinct()
    {
        using JsonDocument data = Data();
        string[] declared =
        [
            .. data.RootElement.GetProperty("applications").EnumerateObject()
                .SelectMany(application => application.Value.GetProperty("places").EnumerateObject()
                    .Where(place => place.Value.TryGetProperty("address", out _)).Select(place => place.Name))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
        ];
        Assert.That(ApplicationPlaces.PlaceNames, Is.EqualTo(declared));
    }

    // BAXY Renew cu (C04): only a place whose slot is a game's number belongs to a game catalog.
    [TestCase("Steam", "game", "steam")]
    [TestCase("steam", "game", "steam")]
    [TestCase("Steam", "results", null)]
    [TestCase("Steam", "library", null)]
    [TestCase("Spotify", "results", null)]
    [TestCase("Paint", "game", null)]
    public void OnlyAPlaceThatTakesAGameNamesItsCatalog(string application, string place, string? catalog) =>
        Assert.That(ApplicationPlaces.GameCatalogOf(application, place), Is.EqualTo(catalog));

    // NTN2 (Notion H-051): the launcher of a game store, as the data name it; a store no application launches has none.
    [TestCase("epic", "Epic Games Launcher")]
    [TestCase("steam", "Steam")]
    [TestCase("Epic", null)]
    [TestCase("gog", null)]
    [TestCase(null, null)]
    public void AStoreNamesItsLauncher(string? store, string? application) =>
        Assert.That(ApplicationPlaces.ApplicationOfStore(store), Is.EqualTo(application));

    // RVL18 (condition 1): what a game-store check offers, the «results» and «game» places of the launcher of that store,
    // is the store and a game's page there, never a game's start: neither address has the shape of a declared launch act.
    [TestCase("epic", "x y", "x y")]
    [TestCase("steam", "x y", "40800")]
    public void TheStorePlacesAStoreCheckOffersNeverStartAGame(string store, string query, string game)
    {
        string launcher = ApplicationPlaces.ApplicationOfStore(store) ?? throw new AssertionException("no launcher for " + store);
        string results = ApplicationPlaces.Address(launcher, "results", query) ?? throw new AssertionException("no results place");
        string page = ApplicationPlaces.Address(launcher, "game", game) ?? throw new AssertionException("no game place");
        Assert.Multiple(() =>
        {
            Assert.That(ApplicationPlaces.GameOfAddress(results, "launch"), Is.Null);
            Assert.That(ApplicationPlaces.GameOfAddress(page, "launch"), Is.Null);
            Assert.That(results, Does.Contain("store"));
            Assert.That(page, Does.Contain("store"));
        });
    }
}
