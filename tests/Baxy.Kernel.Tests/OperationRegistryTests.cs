using System.Text.Json;
using Baxy.Kernel.Operations;
using Baxy.Kernel.Policy;
using NUnit.Framework;

namespace Baxy.Kernel.Tests;

[TestFixture]
public sealed class OperationRegistryTests
{
    [Test]
    public void Registry_orders_canonical_names_and_resolves_exactly()
    {
        var zeta = new StubHandler("note.read");
        var alpha = new StubHandler("app.close");
        var registry = new OperationRegistry([zeta, alpha]);

        Assert.That(registry.Definitions.Select(static item => item.Name),
            Is.EqualTo(new[] { "app.close", "note.read" }));
        Assert.That(registry.TryGet("note.read", out IOperationHandler? resolved), Is.True);
        Assert.That(resolved, Is.SameAs(zeta));
        Assert.That(registry.TryGet("NOTE.READ", out _), Is.False);
    }

    [Test]
    public void Registry_rejects_duplicates_and_noncanonical_names()
    {
        Assert.That(
            () => new OperationRegistry([new StubHandler("note.read"), new StubHandler("note.read")]),
            Throws.ArgumentException);
        Assert.That(
            () => new OperationRegistry([new StubHandler("terminal_run")]),
            Throws.ArgumentException);
    }

    // D3 (DECISIONES_DUENO_2026-09-20.md): only the destructive or irreparable asks
    // in normal mode; privacy_sensitive and external effects that reach
    // no other person go direct.
    [TestCase(OperationRisk.ReadOnly, PolicyDecision.Allow)]
    [TestCase(OperationRisk.Reversible, PolicyDecision.Allow)]
    [TestCase(OperationRisk.Sensitive, PolicyDecision.Allow)]
    [TestCase(OperationRisk.External, PolicyDecision.Allow)]
    [TestCase(OperationRisk.Irreversible, PolicyDecision.RequireConfirmation)]
    public void Policy_is_proportional_and_fail_closed(
        OperationRisk risk,
        PolicyDecision expected)
    {
        Assert.That(RiskPolicy.Evaluate(risk), Is.EqualTo(expected));
    }

    // Decisión del dueño 2026-11-02 («bypass no debe pedir confirmación nunca»): Bypass asks nothing, a message to another
    // person included (it asked from 2026-10-21); normal mode still asks for it.
    [TestCase("message.send", PolicyDecision.Allow)]
    [TestCase("message.send.test", PolicyDecision.Allow)]
    [TestCase("app.close", PolicyDecision.Allow)]
    [TestCase("email.send", PolicyDecision.Allow)]
    public void BypassAsksNothingAndNormalModeAsksForAMessage(string operation, PolicyDecision expected)
    {
        ProductOperationDescriptor descriptor = ProductCatalog.GetRequired(operation);
        Assert.Multiple(() =>
        {
            Assert.That(
                RiskPolicy.Evaluate(ProductCatalog.ToPolicyRisk(descriptor.Risk), ConfirmationMode.Bypass, operation),
                Is.EqualTo(expected));
            if (operation == "message.send")
                Assert.That(
                    RiskPolicy.Evaluate(ProductCatalog.ToPolicyRisk(descriptor.Risk), ConfirmationMode.Normal, operation),
                    Is.EqualTo(PolicyDecision.RequireConfirmation));
        });
    }

    // D3: what reaches another person keeps asking; playing, navigating, clicking,
    // copying, capturing, typing, radios and settings do not. Installing asks since
    // the owner's decision 8 (2026-10-10, PROMPT_ESTABILIZACION: «en modo Normal BAXY
    // confirma ... instalar o desinstalar»), which replaced D3's «installing goes direct». Decisión del dueño 2026-10-25
    // («que Baxy no te moleste todo el tiempo… sino para cosas que realmente son peligrosas»): an event in the owner's
    // own calendar goes directly; the test message (a saved destination, a real email by mail), the game library
    // (installing adds to the account, cancelling uninstalls what was downloaded) and closing what may hold work still
    // ask.
    [TestCase("message.send.test", PolicyDecision.RequireConfirmation)]
    [TestCase("email.send", PolicyDecision.RequireConfirmation)]
    // message.send asks in normal mode (BypassAsksNothingAndNormalModeAsksForAMessage).
    [TestCase("email.latest.reply", PolicyDecision.RequireConfirmation)]
    [TestCase("media.play.query", PolicyDecision.Allow)]
    [TestCase("streaming.play.named", PolicyDecision.Allow)]
    [TestCase("browser.navigate.named", PolicyDecision.Allow)]
    [TestCase("input.visible.click", PolicyDecision.Allow)]
    [TestCase("calendar.event.create", PolicyDecision.Allow)]
    [TestCase("capture.screenshot", PolicyDecision.Allow)]
    [TestCase("clipboard.read.text", PolicyDecision.Allow)]
    [TestCase("input.text.type", PolicyDecision.Allow)]
    [TestCase("wifi.radio.set", PolicyDecision.Allow)]
    [TestCase("bluetooth.device.pair", PolicyDecision.Allow)]
    [TestCase("system.settings.set", PolicyDecision.Allow)]
    // Encargo 76 (banco diag-fd2b, F13 6 of 6): the model turned the owner's memory on unasked after a save failed with
    // memory_disabled. Turning on what the owner switched off for their privacy waits for their «sí»; off goes directly.
    [TestCase("memory.enable", PolicyDecision.RequireConfirmation)]
    [TestCase("memory.disable", PolicyDecision.Allow)]
    [TestCase("game.install.named", PolicyDecision.RequireConfirmation)]
    [TestCase("package.install", PolicyDecision.RequireConfirmation)]
    [TestCase("game.uninstall.named", PolicyDecision.RequireConfirmation)]
    [TestCase("game.launch", PolicyDecision.Allow)]
    [TestCase("game.install.cancel", PolicyDecision.RequireConfirmation)]
    [TestCase("game.install.cancel.active", PolicyDecision.RequireConfirmation)]
    [TestCase("memory.forget", PolicyDecision.RequireConfirmation)]
    // GUAM2 (MEM1, banco: «quita la memoria» → memory.session.clear borró lo recordado sin «sí» y dejó la memoria
    // encendida, 4-5 de 15): erasing what BAXY remembers is the person's to confirm, whichever memory call erases it.
    [TestCase("memory.session.clear", PolicyDecision.RequireConfirmation)]
    [TestCase("system.process.terminate.named", PolicyDecision.RequireConfirmation)]
    [TestCase("system.recyclebin.empty", PolicyDecision.RequireConfirmation)]
    [TestCase("window.close.all", PolicyDecision.RequireConfirmation)]
    [TestCase("app.close", PolicyDecision.RequireConfirmation)]
    [TestCase("app.restart", PolicyDecision.RequireConfirmation)]
    [TestCase("system.power", PolicyDecision.Allow)]
    [TestCase("input.scroll", PolicyDecision.Allow)]
    public void Normal_mode_asks_only_for_the_destructive_or_what_reaches_another_person(
        string operation,
        PolicyDecision expected)
    {
        ProductOperationDescriptor descriptor = ProductCatalog.GetRequired(operation);
        Assert.That(
            RiskPolicy.Evaluate(ProductCatalog.ToPolicyRisk(descriptor.Risk), ConfirmationMode.Normal, operation),
            Is.EqualTo(expected));
        Assert.That(
            RiskPolicy.Evaluate(ProductCatalog.ToPolicyRisk(descriptor.Risk), ConfirmationMode.Bypass, operation),
            Is.EqualTo(PolicyDecision.Allow));
    }

    // Computer use (CONTRATO_VISTA_ACCION.md §2.1, D15): the step's exact
    // arguments decide whether it reaches a person — a voice channel, a call, a
    // send button, Enter over a message composer — and only then it asks.
    [TestCase("input.visible.click", """{"label":"Cotele (canal de voz)"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"General, voice channel"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"Llamar"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"Enviar"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"Send message"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"Biblioteca"}""", PolicyDecision.Allow)]
    [TestCase("input.visible.click", """{"label":"Cotele"}""", PolicyDecision.Allow)]
    [TestCase("input.visible.click", """{"label":"Recall the callback"}""", PolicyDecision.Allow)]
    [TestCase("input.visible.click", """{"label":"Publicar"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"Post"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"Responder a todos"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"Reply"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"Comentar"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"Comment"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"Compartir"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"Share"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"Unirse"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"Join meeting"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"Comentarios (12)"}""", PolicyDecision.Allow)]
    [TestCase("input.visible.click", """{"label":"Shared with me"}""", PolicyDecision.Allow)]
    [TestCase("input.visible.click", """{"label":"Postres"}""", PolicyDecision.Allow)]
    [TestCase("input.visible.click", """{"label":"Respuestas guardadas"}""", PolicyDecision.Allow)]
    // Lectura-ruta (r9 v3-06): the mail window's «Enviar búsqueda» submits its own search and reaches nobody; an
    // inquiry or a search sent to someone still asks.
    [TestCase("input.visible.click", """{"label":"Enviar búsqueda"}""", PolicyDecision.Allow)]
    [TestCase("input.visible.click", """{"label":"Submit search"}""", PolicyDecision.Allow)]
    // Review of the branch (finding 6): «Submit» is no send verb, so the row above held before the change; these held
    // RequireConfirmation before it (SendAct reads «Send» / «Enviar» at the head).
    [TestCase("input.visible.click", """{"label":"Send search"}""", PolicyDecision.Allow)]
    [TestCase("input.visible.click", """{"label":"Enviar la búsqueda"}""", PolicyDecision.Allow)]
    [TestCase("input.visible.click", """{"label":"Send search to Ana"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"Enviar consulta"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"Enviar búsqueda a Ana"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"Send"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.key.press", """{"key":"enter","target":"message_composer"}""", PolicyDecision.RequireConfirmation)]
    // Revisión 2026-10-22 (K-2): Enter or space that declares neither where the keyboard is nor what it lands on may
    // send what message_draft left written: it asks. Declared on a text field, it goes directly.
    [TestCase("input.key.press", """{"key":"enter"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.key.press", """{"key":"space","window":4660}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.key.press", """{"key":"enter","target":"text_field"}""", PolicyDecision.Allow)]
    [TestCase("input.key.press", """{"key":"space","target":"text_field"}""", PolicyDecision.Allow)]
    [TestCase("input.key.press", """{"key":"tab"}""", PolicyDecision.Allow)]
    [TestCase("input.key.press", """{"key":"escape","target":"message_composer"}""", PolicyDecision.Allow)]
    // Safety review 2026-10-07: the send verb opens the label whatever follows it, a shortcut hint or a format
    // character does not hide it, and space on a composer's send control sends like Enter.
    [TestCase("input.key.press", """{"key":"space","target":"message_composer"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"Enviar a Nube77"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"Send Friend Request"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"Reenviar"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"Forward"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"Invitar"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"Invite people to this server"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"Enviar (Ctrl+Enter)"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"En\u200Bviar"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("input.visible.click", """{"label":"Enviados"}""", PolicyDecision.Allow)]
    [TestCase("input.visible.click", """{"label":"Invitaciones"}""", PolicyDecision.Allow)]
    public void Normal_mode_asks_when_the_exact_step_reaches_another_person(
        string operation,
        string arguments,
        PolicyDecision expected)
    {
        ProductOperationDescriptor descriptor = ProductCatalog.GetRequired(operation);
        using JsonDocument document = JsonDocument.Parse(arguments);
        Assert.Multiple(() =>
        {
            Assert.That(
                RiskPolicy.Evaluate(
                    ProductCatalog.ToPolicyRisk(descriptor.Risk), ConfirmationMode.Normal, operation, document.RootElement),
                Is.EqualTo(expected));
            Assert.That(
                RiskPolicy.Evaluate(
                    ProductCatalog.ToPolicyRisk(descriptor.Risk), ConfirmationMode.Bypass, operation, document.RootElement),
                Is.EqualTo(PolicyDecision.Allow));
        });
    }

    // A click that cannot be taken back — buying, paying, deleting, uninstalling — asks in normal mode like one that
    // reaches a person, but it is not one: it never marks a mission as having joined anybody.
    [TestCase("Comprar ahora", true)]
    [TestCase("Buy now", true)]
    // Uso real 2026-10-21: the imperative with its pronoun opened a checkout unasked.
    [TestCase("Cómpralo ya", true)]
    [TestCase("Compra ahora", true)]
    [TestCase("Comprarlo", true)]
    [TestCase("Purchase", true)]
    [TestCase("Pre-order", true)]
    [TestCase("Adquirir", true)]
    [TestCase("Págalo", true)]
    [TestCase("Compras", false)]
    [TestCase("Historial de compras", false)]
    [TestCase("Pagar", true)]
    [TestCase("Pay $4.99", true)]
    [TestCase("Proceed to checkout", true)]
    [TestCase("Realizar pedido", true)]
    [TestCase("Place your order", true)]
    [TestCase("Eliminar", true)]
    [TestCase("Borrar historial", true)]
    [TestCase("Delete", true)]
    [TestCase("Desinstalar", true)]
    [TestCase("Uninstall", true)]
    // Safety review 2026-10-07: a destructive verb anywhere in a short label, the Delete key outside a text field.
    [TestCase("No guardar", true)]
    [TestCase("Don't save", true)]
    [TestCase("Descartar cambios", true)]
    [TestCase("Discard", true)]
    [TestCase("Cerrar sin guardar", true)]
    [TestCase("Mover a la papelera", true)]
    [TestCase("Move to Trash", true)]
    [TestCase("Vaciar papelera de reciclaje", true)]
    [TestCase("Empty Recycle Bin", true)]
    [TestCase("Quitar", true)]
    [TestCase("Quitar de la biblioteca", true)]
    [TestCase("Remove", true)]
    [TestCase("Limpiar", true)]
    [TestCase("Clear all", true)]
    [TestCase("Archivo: eliminar", true)]
    [TestCase("Delete (Supr)", true)]
    [TestCase("Eli\u200Bminar", true)]
    // Decisión del dueño 2026-10-25 («que Baxy no te moleste todo el tiempo… sino para cosas que realmente son
    // peligrosas»): quitar, remove, limpiar, clear, vaciar, empty or descartar whose harmless object (the mute, a filter,
    // a search, a format, a notification, a selection) ends the label destroys nothing; they all asked before. Anything
    // after the object may name what it is taken from, so it asks, as clearing a history, emptying the bin and
    // discarding changes do.
    [TestCase("Quitar silencio", false)]
    [TestCase("Quitar filtro", false)]
    [TestCase("Remove filter", false)]
    [TestCase("Clear filters", false)]
    [TestCase("Limpiar búsqueda", false)]
    [TestCase("Clear search", false)]
    [TestCase("Quitar formato", false)]
    [TestCase("Clear format", false)]
    [TestCase("Descartar notificación", false)]
    [TestCase("Clear all notifications", false)]
    [TestCase("Limpiar notificaciones", false)]
    [TestCase("Vaciar selección", false)]
    [TestCase("Clear selection", false)]
    [TestCase("Unmute", false)]
    [TestCase("Quitar búsqueda del historial", true)]
    [TestCase("Remove search from history", true)]
    [TestCase("Remove selection from library", true)]
    [TestCase("Quitar los filtros de la tabla", true)]
    [TestCase("Clear search history", true)]
    [TestCase("Limpiar historial de búsqueda", true)]
    [TestCase("Clear history", true)]
    [TestCase("Vaciar papelera", true)]
    [TestCase("Empty recycle bin", true)]
    [TestCase("Descartar cambios", true)]
    [TestCase("Quitar filtro y eliminar", true)]
    [TestCase("Borrar búsqueda", true)]
    [TestCase("Elementos eliminados", false)]
    [TestCase("Deleted items", false)]
    [TestCase("You can remove any of these items from your list later", false)]
    [TestCase("Carrito de compras", false)]
    [TestCase("Payment methods", false)]
    [TestCase("Papelera de reciclaje", false)]
    [TestCase("Biblioteca", false)]
    public void Normal_mode_asks_before_a_click_that_cannot_be_undone(string label, bool asks)
    {
        ProductOperationDescriptor descriptor = ProductCatalog.GetRequired("input.visible.click");
        using JsonDocument document = JsonDocument.Parse(JsonSerializer.Serialize(new { label }));
        Assert.Multiple(() =>
        {
            Assert.That(RiskPolicy.CannotBeUndone("input.visible.click", document.RootElement), Is.EqualTo(asks));
            Assert.That(RiskPolicy.ReachesAPerson("input.visible.click", document.RootElement), Is.False);
            Assert.That(
                RiskPolicy.Evaluate(
                    ProductCatalog.ToPolicyRisk(descriptor.Risk), ConfirmationMode.Normal, "input.visible.click", document.RootElement),
                Is.EqualTo(asks ? PolicyDecision.RequireConfirmation : PolicyDecision.Allow));
            Assert.That(RiskPolicy.CannotBeUndone("input.key.press", document.RootElement), Is.False);
        });
    }

    // Goal v3 point 2 (overwrite guard): the click the mission marks as writing over a file that already exists asks,
    // whatever its label («Sí»); the same label without the mark does not (a «Sí» on any other dialog).
    [TestCase("""{"label":"Sí","consequence":"overwrite"}""", true)]
    [TestCase("""{"label":"Reemplazar","consequence":"overwrite"}""", true)]
    [TestCase("""{"consequence":null,"label":"Sí"}""", false)]
    [TestCase("""{"label":"Sí","consequence":null}""", false)]
    [TestCase("""{"consequence":null,"label":"Reemplazar todo"}""", false)]
    public void Normal_mode_asks_before_a_click_that_writes_over_a_file(string arguments, bool asks)
    {
        ProductOperationDescriptor descriptor = ProductCatalog.GetRequired("input.visible.click");
        using JsonDocument document = JsonDocument.Parse(arguments);
        Assert.Multiple(() =>
        {
            Assert.That(OperationArgumentValidator.IsValid(document.RootElement, descriptor.ArgumentsSchema), Is.True);
            Assert.That(RiskPolicy.CannotBeUndone("input.visible.click", document.RootElement), Is.EqualTo(asks));
            Assert.That(
                RiskPolicy.Evaluate(
                    ProductCatalog.ToPolicyRisk(descriptor.Risk), ConfirmationMode.Normal, "input.visible.click", document.RootElement),
                Is.EqualTo(asks ? PolicyDecision.RequireConfirmation : PolicyDecision.Allow));
            Assert.That(
                RiskPolicy.Evaluate(
                    ProductCatalog.ToPolicyRisk(descriptor.Risk), ConfirmationMode.Bypass, "input.visible.click", document.RootElement),
                Is.EqualTo(PolicyDecision.Allow));
        });
    }

    // Goal v3 point 0, fix 3 (search burst): the result a search chooses is pressed like the label, so a voice channel
    // or a removal chosen there asks, bound to this invocation; the search alone (no result named yet) does not.
    [TestCase("""{"consequence":null,"label":"Buscar","search":"Cotele"}""", false)]
    [TestCase("""{"consequence":null,"label":"Buscar","search":"Cotele","choose":"Cotele"}""", false)]
    [TestCase("""{"consequence":null,"label":"Buscar","search":"General","choose":"General (canal de voz)"}""", true)]
    [TestCase("""{"consequence":null,"label":"Buscar","search":"pruebas","choose":"Eliminar pruebas"}""", true)]
    public void Normal_mode_asks_before_a_search_burst_that_chooses_what_reaches_a_person(string arguments, bool asks)
    {
        ProductOperationDescriptor descriptor = ProductCatalog.GetRequired("input.visible.click");
        using JsonDocument document = JsonDocument.Parse(arguments);
        Assert.Multiple(() =>
        {
            Assert.That(OperationArgumentValidator.IsValid(document.RootElement, descriptor.ArgumentsSchema), Is.True);
            Assert.That(
                RiskPolicy.Evaluate(
                    ProductCatalog.ToPolicyRisk(descriptor.Risk), ConfirmationMode.Normal, "input.visible.click", document.RootElement),
                Is.EqualTo(asks ? PolicyDecision.RequireConfirmation : PolicyDecision.Allow));
        });
    }

    // Goal v3 B3 (orders in closed menus): a control opened by its arrow, its context menu or a double click is a click
    // like any other for the policy: the label it names asks when it removes or reaches a person; opening a split
    // button's list or a tab's menu does not. A manner outside the catalog is no argument.
    [TestCase("""{"consequence":null,"label":"Nueva pestaña","index":2,"manner":"open","window":4660}""", false)]
    [TestCase("""{"consequence":null,"label":"Windows PowerShell","index":0,"manner":"menu"}""", false)]
    [TestCase("""{"consequence":null,"label":"Eliminar","index":4,"manner":"double"}""", true)]
    [TestCase("""{"consequence":null,"label":"Eliminar pruebas","index":4,"manner":"menu"}""", true)]
    [TestCase("""{"consequence":null,"label":"General (canal de voz)","index":3,"manner":"double"}""", true)]
    public void A_click_in_another_manner_asks_as_the_click_on_its_label_does(string arguments, bool asks)
    {
        ProductOperationDescriptor descriptor = ProductCatalog.GetRequired("input.visible.click");
        using JsonDocument document = JsonDocument.Parse(arguments);
        Assert.Multiple(() =>
        {
            Assert.That(OperationArgumentValidator.IsValid(document.RootElement, descriptor.ArgumentsSchema), Is.True);
            Assert.That(
                RiskPolicy.Evaluate(
                    ProductCatalog.ToPolicyRisk(descriptor.Risk), ConfirmationMode.Normal, "input.visible.click", document.RootElement),
                Is.EqualTo(asks ? PolicyDecision.RequireConfirmation : PolicyDecision.Allow));
        });
    }

    [TestCase("""{"label":"Nueva pestaña","index":2,"manner":"right"}""")]
    [TestCase("""{"label":"Nueva pestaña","index":2,"manner":""}""")]
    // Auditoría K9: collapse and dismiss were sent only by the retired mission.
    [TestCase("""{"label":"Fuente","index":2,"manner":"collapse","window":4660}""")]
    [TestCase("""{"label":"Windows PowerShell","index":2,"manner":"dismiss"}""")]
    public void A_manner_outside_the_catalog_is_no_argument(string arguments)
    {
        ProductOperationDescriptor descriptor = ProductCatalog.GetRequired("input.visible.click");
        using JsonDocument document = JsonDocument.Parse(arguments);
        Assert.That(OperationArgumentValidator.IsValid(document.RootElement, descriptor.ArgumentsSchema), Is.False);
    }

    [TestCase("""{"key":"delete"}""", true)]
    [TestCase("""{"key":"delete","target":"message_composer"}""", true)]
    [TestCase("""{"key":"delete","target":"text_field"}""", false)]
    [TestCase("""{"key":"backspace"}""", false)]
    // Goal v3 point 2: Enter or Space the mission marks as writing over a file (the focused «Sí» of the warning) asks;
    // the same key unmarked does not.
    [TestCase("""{"key":"enter","consequence":"overwrite"}""", true)]
    [TestCase("""{"key":"space","consequence":"overwrite","window":4660}""", true)]
    [TestCase("""{"key":"enter","target":"text_field"}""", false)]
    [TestCase("""{"key":"enter","target":"text_field","consequence":null}""", false)]
    public void The_delete_key_asks_unless_the_keyboard_is_on_a_text_field(string arguments, bool asks)
    {
        ProductOperationDescriptor descriptor = ProductCatalog.GetRequired("input.key.press");
        using JsonDocument document = JsonDocument.Parse(arguments);
        Assert.Multiple(() =>
        {
            Assert.That(OperationArgumentValidator.IsValid(document.RootElement, descriptor.ArgumentsSchema), Is.True);
            Assert.That(RiskPolicy.CannotBeUndone("input.key.press", document.RootElement), Is.EqualTo(asks));
            Assert.That(
                RiskPolicy.Evaluate(
                    ProductCatalog.ToPolicyRisk(descriptor.Risk), ConfirmationMode.Normal, "input.key.press", document.RootElement),
                Is.EqualTo(asks ? PolicyDecision.RequireConfirmation : PolicyDecision.Allow));
        });
    }

    // Decisión del dueño 2026-10-25 («que Baxy no te moleste todo el tiempo… sino para cosas que realmente son
    // peligrosas»): Ctrl+W closes a tab or a window gracefully and goes directly (it asked before, auditoría final 2,
    // fila 9); the application's own «No guardar» is what asks. No shortcut asks.
    [TestCase("""{"key":"ctrl_w"}""", PolicyDecision.Allow)]
    [TestCase("""{"key":"ctrl_w","window":4660}""", PolicyDecision.Allow)]
    [TestCase("""{"key":"ctrl_t"}""", PolicyDecision.Allow)]
    [TestCase("""{"key":"ctrl_s"}""", PolicyDecision.Allow)]
    // Holdout v5 V5E023: Ctrl+End and Ctrl+Home only move the caret, on a text field or anywhere.
    [TestCase("""{"key":"ctrl_end"}""", PolicyDecision.Allow)]
    [TestCase("""{"key":"ctrl_home","target":"text_field","window":4660}""", PolicyDecision.Allow)]
    [TestCase("""{"key":"ctrl_end","target":"message_composer"}""", PolicyDecision.Allow)]
    public void Shortcuts_go_without_asking_ctrl_w_too(string arguments, PolicyDecision expected)
    {
        ProductOperationDescriptor descriptor = ProductCatalog.GetRequired("input.key.press");
        using JsonDocument document = JsonDocument.Parse(arguments);
        Assert.Multiple(() =>
        {
            Assert.That(OperationArgumentValidator.IsValid(document.RootElement, descriptor.ArgumentsSchema), Is.True);
            Assert.That(
                RiskPolicy.Evaluate(
                    ProductCatalog.ToPolicyRisk(descriptor.Risk), ConfirmationMode.Normal, "input.key.press", document.RootElement),
                Is.EqualTo(expected));
            Assert.That(
                RiskPolicy.Evaluate(
                    ProductCatalog.ToPolicyRisk(descriptor.Risk), ConfirmationMode.Bypass, "input.key.press", document.RootElement),
                Is.EqualTo(PolicyDecision.Allow));
        });
    }

    // Revisión 2026-10-22 (K-1): input.pointer.control's click presses whatever lies under the pointer, in a window no
    // step named and under no label the policy can judge (it may send, buy or delete): it asks, as Suprimir outside a
    // text field does. Moving the pointer and scrolling press nothing; bypass never asks.
    [TestCase("""{"action":"click"}""", PolicyDecision.RequireConfirmation)]
    [TestCase("""{"action":"move_center"}""", PolicyDecision.Allow)]
    [TestCase("""{"action":"scroll_down"}""", PolicyDecision.Allow)]
    public void A_click_where_the_pointer_lies_asks(string arguments, PolicyDecision expected)
    {
        ProductOperationDescriptor descriptor = ProductCatalog.GetRequired("input.pointer.control");
        using JsonDocument document = JsonDocument.Parse(arguments);
        Assert.Multiple(() =>
        {
            Assert.That(OperationArgumentValidator.IsValid(document.RootElement, descriptor.ArgumentsSchema), Is.True);
            Assert.That(
                RiskPolicy.Evaluate(
                    ProductCatalog.ToPolicyRisk(descriptor.Risk), ConfirmationMode.Normal, "input.pointer.control", document.RootElement),
                Is.EqualTo(expected));
            Assert.That(
                RiskPolicy.Evaluate(
                    ProductCatalog.ToPolicyRisk(descriptor.Risk), ConfirmationMode.Bypass, "input.pointer.control", document.RootElement),
                Is.EqualTo(PolicyDecision.Allow));
        });
    }

    // Closing every tab of the person's browser loses their session: that exact
    // argument asks in normal mode; any other action on the browser does not.
    [TestCase("close_all", PolicyDecision.RequireConfirmation)]
    [TestCase("close", PolicyDecision.Allow)]
    [TestCase("new_tab", PolicyDecision.Allow)]
    [TestCase("back", PolicyDecision.Allow)]
    public void Normal_mode_asks_before_closing_every_tab_and_bypass_does_not(
        string action,
        PolicyDecision expected)
    {
        ProductOperationDescriptor descriptor = ProductCatalog.GetRequired("browser.control");
        using JsonDocument document = JsonDocument.Parse("{\"action\":\"" + action + "\"}");
        OperationRisk risk = ProductCatalog.ToPolicyRisk(descriptor.Risk);
        Assert.Multiple(() =>
        {
            Assert.That(
                RiskPolicy.Evaluate(risk, ConfirmationMode.Normal, descriptor.Name, document.RootElement),
                Is.EqualTo(expected));
            Assert.That(
                RiskPolicy.Evaluate(risk, ConfirmationMode.Bypass, descriptor.Name, document.RootElement),
                Is.EqualTo(PolicyDecision.Allow));
            Assert.That(
                RiskPolicy.Evaluate(risk, ConfirmationMode.Normal, "browser.navigate", document.RootElement),
                Is.EqualTo(PolicyDecision.Allow),
                "the rule is the operation and its argument together");
        });
    }

    // Uso real 03-11 (U53): «cierra también la de runpod» could only close the active tab (Outlook): the call had no way
    // to name another. The tab is named by an optional argument; without it the active one is closed, as before.
    [TestCase("{\"action\":\"close\",\"tab\":\"runpod\"}", true)]
    [TestCase("{\"action\":\"close\"}", true)]
    [TestCase("{\"action\":\"close\",\"tab\":\" \"}", false)]
    [TestCase("{\"action\":\"close\",\"tab\":3}", false)]
    // Uso real 03-11 (U64): a request to go to a named tab had no action that goes to a tab.
    [TestCase("{\"action\":\"switch_tab\",\"tab\":\"Run pod\"}", true)]
    [TestCase("{\"action\":\"switch\",\"tab\":\"Run pod\"}", false)]
    public void A_tab_to_close_is_named_by_an_optional_argument(string arguments, bool valid)
    {
        ProductOperationDescriptor descriptor = ProductCatalog.GetRequired("browser.control");
        using JsonDocument document = JsonDocument.Parse(arguments);

        Assert.That(OperationArgumentValidator.IsValid(document.RootElement, descriptor.ArgumentsSchema), Is.EqualTo(valid));
    }

    [TestCase(OperationRisk.Irreversible, ConfirmationMode.Bypass, PolicyDecision.Allow)]
    [TestCase(OperationRisk.Sensitive, ConfirmationMode.Bypass, PolicyDecision.Allow)]
    [TestCase(OperationRisk.External, ConfirmationMode.Bypass, PolicyDecision.Allow)]
    [TestCase(OperationRisk.Reversible, ConfirmationMode.Normal, PolicyDecision.Allow)]
    public void Confirmation_mode_is_one_setting_on_the_same_path(
        OperationRisk risk,
        ConfirmationMode mode,
        PolicyDecision expected)
    {
        Assert.That(RiskPolicy.Evaluate(risk, mode), Is.EqualTo(expected));
    }

    private sealed class StubHandler(string name) : IOperationHandler
    {
        public OperationDefinition Definition { get; } =
            new(name, OperationRisk.ReadOnly, "Test operation.");

        public ValueTask<OperationOutcome> ExecuteAsync(
            OperationInvocation invocation,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(OperationOutcome.Success(JsonDocument.Parse("{}").RootElement.Clone()));
        }
    }
}
