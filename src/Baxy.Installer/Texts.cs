using System.Globalization;

namespace Baxy.Installer;

/// <summary>What BAXY says in its installer, in the first person and tuteando, as in documentacion/00_IDENTIDAD.md.
/// An underscore marks a button's Alt key. What it says aloud is in Assets/voice/lines.json.</summary>
internal sealed class Texts
{
    internal required string Language { get; init; }
    internal required string PreferencesName { get; init; }
    internal required string FaceHappy { get; init; }
    internal required string FaceAsleep { get; init; }
    internal required string FaceWaking { get; init; }
    internal required string FaceSad { get; init; }
    internal required string VoiceLabel { get; init; }
    internal required string On { get; init; }
    internal required string Off { get; init; }
    internal required string TextLabel { get; init; }
    internal required IReadOnlyList<string> TextSizes { get; init; }
    internal required string ColorsLabel { get; init; }
    internal required string ColorDark { get; init; }
    internal required string ColorLight { get; init; }
    internal required string ColorHighContrast { get; init; }
    internal required string LanguageLabel { get; init; }
    internal required string LanguageValue { get; init; }
    internal required string WelcomeTitle { get; init; }
    internal required string WelcomeBody { get; init; }
    internal required string CheckGraphics { get; init; }
    internal required string CheckSpace { get; init; }
    internal required string CheckNothingElse { get; init; }
    internal required string Honest { get; init; }
    internal required string KeysHint { get; init; }
    internal required string LicenseNotice { get; init; }
    internal required string ReadLicense { get; init; }
    internal required string LicenseTitle { get; init; }
    internal required string AgreementChangedTitle { get; init; }
    internal required string AgreementUnknownTitle { get; init; }
    internal required string AgreementHelp { get; init; }
    internal required string Accept { get; init; }
    internal required string Decline { get; init; }
    internal required string Back { get; init; }
    internal required string InstallMe { get; init; }
    internal required string NotNow { get; init; }
    internal required string WarningTitle { get; init; }
    internal required string WarningIntel { get; init; }

    internal required string FailUninstallTitle { get; init; }

    internal required string WarningMemory { get; init; }
    internal required string WarningNone { get; init; }
    internal required string NoGpuTitle { get; init; }
    internal required string WarningHelp { get; init; }

    // VRAM5 (AUD1 F7), INS2: {0} the RAM installed, {1} the least BAXY needs with its model, {2} the RAM free now, {3}
    // the least it needs with a model by API, all in GB (MachineGpu.MinimumRamMib, MinimumApiRamMib).
    internal required string WarningRam { get; init; }

    internal required string WarningRamIntegrated { get; init; }

    internal required string WarningRamHelp { get; init; }

    // INS2 (MIN1): integrated graphics with the RAM for the model; and a PC BAXY does not fit even with a model by API,
    // with the same figures and {4} the GB the installation downloads.
    internal required string WarningIntegrated { get; init; }
    internal required string NoRoomTitle { get; init; }
    internal required string WarningRamEvenByApi { get; init; }
    internal required string WarningRamEvenByApiHelp { get; init; }
    internal required string InstallAnyway { get; init; }
    internal required string WorkingTitle { get; init; }
    internal required string PausedTitle { get; init; }
    internal required string StepWindows { get; init; }
    internal required string StepDownload { get; init; }
    internal required string StepUnpack { get; init; }
    internal required string StateDone { get; init; }
    internal required string StateNow { get; init; }
    internal required string StateNext { get; init; }
    internal required string StatusWindows { get; init; }
    internal required string StatusPermission { get; init; }
    internal required string StatusDownload { get; init; }
    internal required string StatusUnpack { get; init; }
    internal required string StatusPaused { get; init; }
    internal required string Percent { get; init; }
    internal required string ProgressName { get; init; }
    internal required string KeepUsing { get; init; }
    internal required string Pause { get; init; }
    internal required string Resume { get; init; }
    internal required string Cancel { get; init; }
    internal required string DoneTitle { get; init; }
    internal required string DoneBody { get; init; }
    internal required string DoneHelp { get; init; }
    internal required string OpenMe { get; init; }
    internal required string Close { get; init; }
    internal required string FailTitle { get; init; }
    internal required string FailDisk { get; init; }
    internal required string FailDiskHelp { get; init; }
    internal required string FailNetwork { get; init; }
    internal required string FailNetworkHelp { get; init; }
    internal required string FailOpen { get; init; }
    internal required string FailOpenHelp { get; init; }
    internal required string OpenBody { get; init; }
    internal required string OpenHelp { get; init; }
    internal required string OpenClosing { get; init; }
    internal required string OpenStillOpen { get; init; }
    internal required string CloseMeAndGoOn { get; init; }
    internal required string FailDamaged { get; init; }
    internal required string FailDamagedHelp { get; init; }
    internal required string FailWindows { get; init; }
    internal required string FailWindowsHelp { get; init; }
    internal required string FailUnsigned { get; init; }
    internal required string FailUnsignedHelp { get; init; }
    internal required string FailUnsignedUpdateHelp { get; init; }
    internal required string FailOlder { get; init; }
    internal required string FailOlderHelp { get; init; }
    internal required string FailNotBaxys { get; init; }
    internal required string FailNotBaxysHelp { get; init; }
    internal required string FailOther { get; init; }
    internal required string FailOtherHelp { get; init; }
    internal required string NotRegisteredTitle { get; init; }
    internal required string NotRegisteredBody { get; init; }
    internal required string MissingEntry { get; init; }
    internal required string MissingUninstaller { get; init; }
    internal required string MissingShortcut { get; init; }
    internal required string MissingLicenses { get; init; }
    internal required string NotRegisteredHelp { get; init; }
    internal required string NotRegisteredHelpGone { get; init; }
    internal required string Retry { get; init; }
    internal required string UninstallTitle { get; init; }
    internal required string UninstallBody { get; init; }
    internal required string UninstallBodyShared { get; init; }
    internal required string UninstallRings { get; init; }
    internal required string UninstallRingsKept { get; init; }
    internal required string UninstallSize { get; init; }
    internal required string UninstallKeep { get; init; }
    internal required string UninstallDelete { get; init; }
    internal required string UninstalledTitle { get; init; }

    internal static Texts For(string language) => language == "es" ? Spanish : English;

    /// <summary>INS3: what the registration left out, each part on its own line, as <see cref="RegistrationParts"/> says.</summary>
    internal string NotRegisteredBodyFor(RegistrationParts missing)
    {
        (RegistrationParts Part, string Text)[] parts =
        [
            (RegistrationParts.Entry, MissingEntry),
            (RegistrationParts.Uninstaller, MissingUninstaller),
            (RegistrationParts.Shortcut, MissingShortcut),
            (RegistrationParts.Licenses, MissingLicenses),
        ];
        return string.Join(
            Environment.NewLine,
            parts.Where(part => missing.HasFlag(part.Part)).Select(static part => "• " + part.Text).Prepend(NotRegisteredBody));
    }

    /// <summary>What the uninstall screen says before the person chooses: what the data are, how much room they take
    /// when that is known (INS-9) and, when the uninstall will take alarms or reminders out of Windows
    /// (<see cref="WindowsIntegration.RingsToRemove"/>), that they go either way (INS-1); when they stay because the other
    /// BAXY shares the data (<see cref="WindowsIntegration.RingsKept"/>), how many and why (COX-1). UNI1 (REV8 U1): when
    /// another installed BAXY uses the data (<paramref name="sharedWith"/>, <see cref="WindowsIntegration.DataSharedWith"/>)
    /// the screen offers no «delete your data», and says so and why instead of «you decide whether it stays».</summary>
    internal string UninstallBodyFor(int rings, long dataBytes, string dataFolder, int kept = 0, string? sharedWith = null)
    {
        string start = sharedWith is null ? UninstallBody : string.Format(CultureInfo.CurrentCulture, UninstallBodyShared, sharedWith);
        string body = dataBytes > 0
            ? start + " " + string.Format(CultureInfo.CurrentCulture, UninstallSize, Size(dataBytes), dataFolder)
            : start;
        if (rings > 0)
        {
            return body + " " + UninstallRings;
        }

        return kept > 0 ? body + " " + string.Format(CultureInfo.CurrentCulture, UninstallRingsKept, kept, sharedWith) : body;
    }

    // In the units of the installer's other figures (1 GB = 1,000,000,000 bytes); what is there is never «0 MB».
    private static string Size(long bytes) => bytes >= 1_000_000_000
        ? string.Format(CultureInfo.CurrentCulture, "{0:0.0} GB", bytes / 1e9)
        : string.Format(CultureInfo.CurrentCulture, "{0:0} MB", Math.Max(1, Math.Round(bytes / 1e6)));

    internal static readonly Texts Spanish = new()
    {
        Language = "es",
        PreferencesName = "Cómo prefieres usar el instalador",
        FaceHappy = "BAXY sonríe con los ojos cerrados de alegría",
        FaceAsleep = "BAXY duerme mientras se instala",
        FaceWaking = "BAXY abre los ojos, todavía con sueño",
        FaceSad = "BAXY con cara de pena",
        VoiceLabel = "_Voz",
        On = "sí",
        Off = "no",
        TextLabel = "_Texto",
        TextSizes = ["normal", "grande", "muy grande"],
        ColorsLabel = "_Colores",
        ColorDark = "oscuro",
        ColorLight = "claro",
        ColorHighContrast = "alto contraste",
        LanguageLabel = "_Idioma",
        LanguageValue = "español",
        WelcomeTitle = "Hola, soy BAXY.",
        WelcomeBody = "Voy a vivir en tu PC para manejarlo contigo, por voz o por texto. Pienso aquí mismo, en tu equipo.",
        CheckGraphics = "Encontré tu tarjeta gráfica. Con una NVIDIA de 4 GB funciono en el perfil Esencial; con AMD sigo en pruebas.",
        CheckSpace = "Hay espacio: necesito unos {0:0} GB libres.",
        CheckNothingElse = "Instalo yo lo que falte. Si Windows te pide permiso, acéptalo.",
        Honest = "Mi voz es sintética. Sigo aprendiendo y a veces me equivoco.",
        KeysHint = "Enter instala. Escape sale. Al presionar Alt, cada botón muestra su letra.",
        LicenseNotice = "Al instalarme aceptas mi licencia.",
        ReadLicense = "Ver _licencia",
        LicenseTitle = "Mi licencia.",
        AgreementChangedTitle = "Mi licencia cambió desde la que aceptaste.",
        AgreementUnknownTitle = "Antes de actualizarme, lee mi licencia.",
        AgreementHelp = "Si no la aceptas, no me actualizo y sigues con la versión que tienes.",
        Accept = "La acepto",
        Decline = "No la acepto",
        Back = "Volver",
        InstallMe = "Instalarme",
        NotNow = "Ahora no",
        WarningTitle = "Puede que aquí no me vaya bien.",
        WarningIntel = "Tu PC sólo tiene gráficos Intel, y todavía no me han probado con ellos. Puedo ir muy lento o no funcionar.",
        WarningMemory = "Tu tarjeta gráfica tiene menos de 4 GB de memoria, y yo necesito 4. Es probable que no funcione bien.",
        WarningNone = "No encontré una tarjeta gráfica NVIDIA, AMD o Intel, y sin ella no puedo arrancar en este PC.",
        NoGpuTitle = "No puedo funcionar aquí.",
        WarningHelp = "Con una tarjeta NVIDIA de 4 GB funciono en el perfil Esencial. Con AMD o con gráficos Intel integrados sigo en pruebas. Con menos memoria puedes usar otro modelo (Ajustes → Modelo).",
        WarningRam = "Tu PC tiene {0:0.#} GB de RAM ({2:0.#} libres ahora). Windows 11 pide al menos 4 y yo uso unos 3,7 más con mi modelo: con menos de {1:0.#} GB puedo ir muy lento o no arrancar. Con un modelo por API, que piensa en otro equipo, me bastan unos {3:0.#} GB.",
        WarningRamIntegrated = "Tu PC tiene {0:0.#} GB de RAM ({2:0.#} libres ahora) y sólo gráficos integrados, que usan esa misma RAM para el modelo. Con Windows, el modelo y el resto de mí necesito unos {1:0.#} GB: con menos puedo no arrancar. Con un modelo por API, que piensa en otro equipo, me bastan unos {3:0.#} GB.",
        WarningRamHelp = "Si me instalas igual, puedo pensar con un modelo por API: se elige en Ajustes → Modelo, o con el botón «Usar otro modelo» si no arranco. Todavía no puedo cambiarlo de palabra.",
        WarningIntegrated = "Tu PC sólo tiene gráficos integrados, que usan la RAM del equipo para el modelo, y todavía no me han probado con ellos. Puedo ir muy lento o no funcionar.",
        NoRoomTitle = "En este PC no llego.",
        WarningRamEvenByApi = "Tu PC tiene {0:0.#} GB de RAM y ahora quedan {2:0.#} libres. Windows 11 pide al menos 4, y yo, aun pensando con un modelo por API, uso unos 2 más con la ventana, la voz y la mente: necesito al menos {3:0.#} GB, y unos {1:0.#} con mi modelo. Aquí me cerraría sin poder ayudarte, también con otro modelo.",
        WarningRamEvenByApiHelp = "Haría falta un PC con al menos {3:0.#} GB de RAM. No he bajado nada: si me instalas igual, bajo {4:0.#} GB que en este PC no podrás usar.",
        InstallAnyway = "Instalarme i_gual",
        WorkingTitle = "Me estoy instalando.",
        PausedTitle = "En pausa.",
        StepWindows = "Lo que le falta a Windows",
        StepDownload = "Bajar mi modelo y mi voz",
        StepUnpack = "Dejar todo en su lugar",
        StateDone = "Hecho",
        StateNow = "Ahora",
        StateNext = "Falta",
        StatusWindows = "Revisando lo que le falta a Windows.",
        StatusPermission = "Windows te va a pedir permiso para instalar un componente de Microsoft que necesito.",
        StatusDownload = "Llevo {0:0.0} de {1:0.0} GB.",
        StatusUnpack = "Dejando todo en su lugar.",
        StatusPaused = "Sigo cuando me digas.",
        Percent = "{0} % completado",
        ProgressName = "Avance de la instalación",
        KeepUsing = "Puedes seguir usando tu PC. Si se corta internet, sigo donde quedé.",
        Pause = "_Pausar",
        Resume = "_Seguir",
        Cancel = "Cancelar",
        DoneTitle = "Listo, ya estoy en tu PC.",
        DoneBody = "Me encuentras en el menú Inicio.",
        DoneHelp = "La primera vez tardo unos minutos en despertar, porque reviso mis modelos.",
        OpenMe = "Abrirme",
        Close = "Cerrar",
        FailTitle = "No pude instalarme.",
        FailUninstallTitle = "No pude desinstalarme.",
        FailDisk = "Faltan {0:0.0} GB libres en el disco.",
        FailDiskHelp = "Libera espacio y vuelve a intentarlo. Lo que ya bajé no se pierde.",
        FailNetwork = "No logré conectarme a internet para bajar mis archivos.",
        FailNetworkHelp = "Revisa tu conexión y vuelve a intentarlo. Lo que ya bajé no se pierde.",
        FailOpen = "Ya estoy abierto en este PC.",
        FailOpenHelp = "Ciérrame y vuelve a intentarlo.",
        OpenBody = "Para instalarme tengo que cerrarme antes. Tus datos se quedan.",
        OpenHelp = "«Cerrarme y seguir» me cierra como «Salir de BAXY» en mi icono de la bandeja. Si prefieres, ciérrame tú y vuelve a intentarlo.",
        OpenClosing = "Me estoy cerrando…",
        OpenStillOpen = "No me cerré. Ciérrame con «Salir de BAXY» en mi icono de la bandeja y pulsa «Cerrarme y seguir» otra vez.",
        CloseMeAndGoOn = "Cerrarme y seguir",
        FailDamaged = "Un archivo llegó dañado y no lo voy a usar.",
        FailDamagedHelp = "Vuelve a intentarlo y lo bajo de nuevo.",
        FailWindows = "Windows no pudo instalar un componente que necesito.",
        FailWindowsHelp = "Vuelve a intentarlo. Si Windows te pide permiso, acéptalo.",
        FailUnsigned = "No pude comprobar que esta versión de BAXY venga firmada por quien hace BAXY, así que no instalé nada.",
        FailUnsignedHelp = "Baja el instalador otra vez desde la página de BAXY en GitHub. Si vuelve a pasar, no lo uses. El detalle quedó en {0}.",
        FailOlder = "En esta carpeta ya está BAXY {0}, más nuevo que el {1} que traigo, así que no instalé nada.",
        FailUnsignedUpdateHelp = "Tu BAXY de antes sigue instalada y sin cambios: ábrela desde el menú Inicio. Si vuelve a pasar, no instales esta versión. El detalle quedó en {0}.",
        FailOlderHelp = "Si de verdad quieres el {1}, desinstala primero el {0} eligiendo conservar tus datos.",
        FailNotBaxys = "Junto a mi carpeta hay otra que se llama {0} y lo que tiene dentro no lo reconozco como mío, así que no la toqué y no instalé nada.",
        FailNotBaxysHelp = "Ábrela y mira qué tiene. Si es tuya y la quieres, cámbiale el nombre o muévela. Si no la necesitas, bórrala tú. Después vuelve a intentarlo.",
        FailOther = "{0}",
        FailOtherHelp = "Vuelve a intentarlo. El detalle quedó en {0}.",
        NotRegisteredTitle = "Ya estoy instalado, pero falta un paso.",
        NotRegisteredBody = "No pude dejar:",
        MissingEntry = "mi entrada en «Aplicaciones instaladas», desde donde se me desinstala",
        MissingUninstaller = "la copia nueva del programa que me desinstala (sigue la anterior)",
        MissingShortcut = "mi acceso en el menú Inicio",
        MissingLicenses = "los textos de mi licencia en mi carpeta",
        NotRegisteredHelp = "Reintenta sólo ese paso: no vuelvo a bajar nada. Mientras tanto puedes abrirme desde aquí. El detalle quedó en {0}.",
        NotRegisteredHelpGone = "El instalador que abriste ya no está donde lo abriste, así que repetir este paso no lo arregla: ábrelo otra vez desde donde lo bajaste (o bájalo de nuevo) y deja que termine. Si estaba en una unidad que quitaste, vuelve a ponerla. Mientras tanto puedes abrirme desde aquí. El detalle quedó en {0}.",
        Retry = "Reintentar",
        UninstallTitle = "¿Me desinstalo?",
        UninstallBody = "Tus datos son lo que recuerdo de ti, tus conversaciones, notas y ajustes, las claves que me diste, las capturas de pantalla que guardé y los modelos que bajé después de instalarme. Tú decides si se quedan.",
        UninstallBodyShared = "Tus datos son lo que recuerdo de ti, tus conversaciones, notas y ajustes, las claves que me diste, las capturas de pantalla que guardé y los modelos que bajé después de instalarme. Se quedan: la otra BAXY, en {0}, usa estos mismos datos, así que no te ofrezco borrarlos.",
        UninstallRings = "Las alarmas y los recordatorios que me pediste se quitan de Windows en los dos casos: sin mí no suenan.",
        UninstallRingsKept = "Tus alarmas y recordatorios ({0}) se quedan en Windows y seguirán sonando: la otra BAXY, en {1}, usa estos mismos datos y también son suyos.",
        UninstallSize = "Hoy ocupan {0} en {1}.",
        UninstallKeep = "Desinstalarme y _conservar tus datos",
        UninstallDelete = "Desinstalarme y _borrar tus datos",
        UninstalledTitle = "Ya me desinstalé.",
    };

    internal static readonly Texts English = new()
    {
        Language = "en",
        PreferencesName = "How you prefer to use the installer",
        FaceHappy = "BAXY smiles with its eyes closed in joy",
        FaceAsleep = "BAXY sleeps while it installs",
        FaceWaking = "BAXY opens its eyes, still sleepy",
        FaceSad = "BAXY looks sad",
        VoiceLabel = "_Voice",
        On = "on",
        Off = "off",
        TextLabel = "_Text",
        TextSizes = ["normal", "large", "extra large"],
        ColorsLabel = "_Colors",
        ColorDark = "dark",
        ColorLight = "light",
        ColorHighContrast = "high contrast",
        LanguageLabel = "_Language",
        LanguageValue = "English",
        WelcomeTitle = "Hi, I’m BAXY.",
        WelcomeBody = "I’m going to live on your PC and run it with you, by voice or by text. I think right here, on your computer.",
        CheckGraphics = "I found your graphics card. With a 4 GB NVIDIA card I work in the Essential profile; on AMD I’m still being tested.",
        CheckSpace = "There’s room: I need about {0:0} GB free.",
        CheckNothingElse = "I’ll install whatever is missing. If Windows asks your permission, accept it.",
        Honest = "My voice is synthetic. I’m still learning and I sometimes get things wrong.",
        KeysHint = "Enter installs. Escape leaves. Press Alt and each button shows its letter.",
        LicenseNotice = "By installing me you accept my license.",
        ReadLicense = "Read the licen_se",
        LicenseTitle = "My license.",
        AgreementChangedTitle = "My license changed since the one you accepted.",
        AgreementUnknownTitle = "Before I update, read my license.",
        AgreementHelp = "If you don't accept it, I don't update and you keep the version you have.",
        Accept = "I accept it",
        Decline = "I don't accept it",
        Back = "Back",
        InstallMe = "Install me",
        NotNow = "Not now",
        WarningTitle = "I may not run well here.",
        WarningIntel = "Your PC only has Intel graphics, and I haven’t been tested on them yet. I may be very slow or not work.",
        WarningMemory = "Your graphics card has less than 4 GB of memory, and I need 4. I will probably not work well.",
        WarningNone = "I found no NVIDIA, AMD or Intel graphics card, and I can’t start on this PC without one.",
        NoGpuTitle = "I can’t work here.",
        WarningHelp = "With a 4 GB NVIDIA card I work in the Essential profile. On AMD or integrated Intel graphics I’m still being tested. With less memory you can use another model (Settings → Model).",
        WarningRam = "Your PC has {0:0.#} GB of RAM ({2:0.#} free now). Windows 11 asks for at least 4 and I use about 3.7 more with my model: with less than {1:0.#} GB I may run very slowly or not start. With a model by API, which thinks on another computer, about {3:0.#} GB is enough for me.",
        WarningRamIntegrated = "Your PC has {0:0.#} GB of RAM ({2:0.#} free now) and only integrated graphics, which use that same RAM for the model. With Windows, the model and the rest of me I need about {1:0.#} GB: with less I may not start. With a model by API, which thinks on another computer, about {3:0.#} GB is enough for me.",
        WarningRamHelp = "If you install me anyway, I can think with a model by API: you choose it in Settings → Model, or with the “Use another model” button if I don’t start. I can’t change it by voice yet.",
        WarningIntegrated = "Your PC only has integrated graphics, which use the computer’s RAM for the model, and I haven’t been tested on them yet. I may be very slow or not work.",
        NoRoomTitle = "I don’t fit on this PC.",
        WarningRamEvenByApi = "Your PC has {0:0.#} GB of RAM and {2:0.#} is free now. Windows 11 asks for at least 4, and even thinking with a model by API I use about 2 more for the window, the voice and the mind: I need at least {3:0.#} GB, and about {1:0.#} with my model. Here I would close without being able to help you, with another model too.",
        WarningRamEvenByApiHelp = "It would take a PC with at least {3:0.#} GB of RAM. I haven’t downloaded anything: if you install me anyway, I download {4:0.#} GB you won’t be able to use on this PC.",
        InstallAnyway = "Install me an_yway",
        WorkingTitle = "I’m installing myself.",
        PausedTitle = "Paused.",
        StepWindows = "What Windows is missing",
        StepDownload = "Download my model and voice",
        StepUnpack = "Put everything in place",
        StateDone = "Done",
        StateNow = "Now",
        StateNext = "Next",
        StatusWindows = "Checking what Windows is missing.",
        StatusPermission = "Windows will ask your permission to install a Microsoft component I need.",
        StatusDownload = "{0:0.0} of {1:0.0} GB so far.",
        StatusUnpack = "Putting everything in place.",
        StatusPaused = "I’ll continue when you tell me.",
        Percent = "{0}% complete",
        ProgressName = "Installation progress",
        KeepUsing = "You can keep using your PC. If the internet drops, I’ll continue where I left off.",
        Pause = "_Pause",
        Resume = "Co_ntinue",
        Cancel = "Cancel",
        DoneTitle = "Done, I’m on your PC.",
        DoneBody = "You’ll find me in the Start menu.",
        DoneHelp = "The first time I take a few minutes to wake up, because I check my models.",
        OpenMe = "Open me",
        Close = "Close",
        FailTitle = "I couldn’t install myself.",
        FailUninstallTitle = "I couldn’t uninstall myself.",
        FailDisk = "The disk needs {0:0.0} GB more free space.",
        FailDiskHelp = "Free some space and try again. What I already downloaded is kept.",
        FailNetwork = "I couldn’t connect to the internet to download my files.",
        FailNetworkHelp = "Check your connection and try again. What I already downloaded is kept.",
        FailOpen = "I’m already open on this PC.",
        FailOpenHelp = "Close me and try again.",
        OpenBody = "To install myself I have to close first. Your data stays.",
        OpenHelp = "«Close me and go on» closes me as «Quit BAXY» on my tray icon does. Or close me yourself and try again.",
        OpenClosing = "I’m closing…",
        OpenStillOpen = "I didn’t close. Close me with «Quit BAXY» on my tray icon and press «Close me and go on» again.",
        CloseMeAndGoOn = "Close me and go on",
        FailDamaged = "A file arrived damaged and I won’t use it.",
        FailDamagedHelp = "Try again and I’ll download it again.",
        FailWindows = "Windows couldn’t install a component I need.",
        FailWindowsHelp = "Try again. If Windows asks your permission, accept it.",
        FailUnsigned = "I couldn’t confirm that this version of BAXY is signed by BAXY’s maker, so I installed nothing.",
        FailUnsignedHelp = "Download the installer again from BAXY’s GitHub page. If it happens again, don’t use it. The details are in {0}.",
        FailOlder = "This folder already holds BAXY {0}, newer than the {1} I bring, so I installed nothing.",
        FailUnsignedUpdateHelp = "Your previous BAXY is still installed and unchanged: open it from the Start menu. If it happens again, don’t install this version. The details are in {0}.",
        FailOlderHelp = "If you really want {1}, uninstall {0} first, choosing to keep your data.",
        FailNotBaxys = "Beside my folder there is another one called {0}, and I don’t recognise what it holds as mine, so I didn’t touch it and installed nothing.",
        FailNotBaxysHelp = "Open it and look at what it holds. If it’s yours and you want it, rename it or move it. If you don’t need it, delete it yourself. Then try again.",
        FailOther = "{0}",
        FailOtherHelp = "Try again. The details are in {0}.",
        NotRegisteredTitle = "I’m installed, but one step is missing.",
        NotRegisteredBody = "I couldn’t leave:",
        MissingEntry = "my entry in «Installed apps», where I’m uninstalled from",
        MissingUninstaller = "the new copy of the program that uninstalls me (the previous one stays)",
        MissingShortcut = "my Start menu shortcut",
        MissingLicenses = "my license texts in my folder",
        NotRegisteredHelp = "Try just that step again: I won’t download anything twice. Meanwhile you can open me from here. The details are in {0}.",
        NotRegisteredHelpGone = "The installer you opened is no longer where you opened it from, so repeating this step won’t fix it: open it again from where you downloaded it (or download it again) and let it finish. If it was on a drive you removed, plug it back in. Meanwhile you can open me from here. The details are in {0}.",
        Retry = "Try again",
        UninstallTitle = "Should I uninstall myself?",
        UninstallBody = "Your data is what I remember about you, your conversations, notes and settings, the keys you gave me, the screenshots I saved and the models I downloaded after I was installed. You decide whether it stays.",
        UninstallBodyShared = "Your data is what I remember about you, your conversations, notes and settings, the keys you gave me, the screenshots I saved and the models I downloaded after I was installed. It stays: the other BAXY, in {0}, uses this same data, so I don’t offer to delete it.",
        UninstallRings = "The alarms and reminders you asked me for are removed from Windows either way: they don’t ring without me.",
        UninstallRingsKept = "Your alarms and reminders ({0}) stay in Windows and will keep ringing: the other BAXY, in {1}, uses this same data and they’re its too.",
        UninstallSize = "Today it takes {0} in {1}.",
        UninstallKeep = "Uninstall me and _keep your data",
        UninstallDelete = "Uninstall me and _delete your data",
        UninstalledTitle = "I’ve been uninstalled.",
    };
}
