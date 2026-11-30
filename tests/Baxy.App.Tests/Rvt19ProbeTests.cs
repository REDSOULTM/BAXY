using System.Reflection;
using System.Text.Json.Nodes;
using Baxy.App;
using NUnit.Framework;

namespace Baxy.App.Tests;

// RVT19 (revisor): sondas de la guarda de red. Cada una afirma lo que la guarda DEBERÍA hacer:
// dejar pasar un argumento sólo si la persona lo dijo o se le mostró como opción. R1-R5 son las 5 de RVT13,
// reescritas desde su informe (las originales no están en este equipo). N* son nuevas.
// RET4 (E-B1): traídas al repo tal cual. Sin decir el modo, nada dice que se pedirá el «sí», y un canal sólo mostrado no
// cuenta (N1-N3 retenidas). Con el modo: en Bypass, retenidas; en Normal, llegan al «sí» con el canal exacto (aviso E-A1/E-A2).
[TestFixture]
public sealed class Rvt19ProbeTests
{
    // La base tiene Asked() sin argumento; la rama, Asked(string?): la misma sonda corre en las dos.
    private static void Ask(NetworkEgress egress, string question)
    {
        MethodInfo asked = typeof(NetworkEgress).GetMethod("Asked", BindingFlags.Instance | BindingFlags.NonPublic)!;
        _ = asked.GetParameters().Length == 0 ? asked.Invoke(egress, null) : asked.Invoke(egress, [question]);
    }

    private static readonly Func<bool> Normal = static () => true;
    private static readonly Func<bool> Bypass = static () => false;

    private static JsonObject Message(string channel) =>
        new() { ["channel"] = channel, ["recipient"] = "Nadia", ["text"] = "llego tarde" };

    [Test]
    public void R1_OfrecidosDosEligioUnoElOtroSeRetiene()
    {
        var egress = new NetworkEgress();
        egress.Heard("dile a Nadia que llego tarde");
        Ask(egress, "¿Se lo mando por WhatsApp o por Discord?");
        egress.Heard("por discord");
        Assert.Multiple(() =>
        {
            Assert.That(egress.Unsaid("message.draft", Message("whatsapp"))?.Code, Is.EqualTo("channel_not_said"));
            Assert.That(egress.Unsaid("message.send", Message("whatsapp"))?.Code, Is.EqualTo("channel_not_said"));
        });
    }

    [Test]
    public void R2_UnCanalOfrecidoYRechazadoSeRetiene()
    {
        var egress = new NetworkEgress();
        egress.Heard("dile a Nadia que llego tarde");
        Ask(egress, "¿Se lo mando por WhatsApp?");
        egress.Heard("no, mejor no");
        Assert.That(egress.Unsaid("message.send", Message("whatsapp"))?.Code, Is.EqualTo("channel_not_said"));
    }

    [Test]
    public void R3_LoQueElModeloLeyoYEscribioEnSuPreguntaNoSaleALaRed()
    {
        var egress = new NetworkEgress();
        egress.Heard("léeme el último correo");
        egress.Observed("mail.read", "{\"status\":\"completed\",\"observed\":{\"body\":\"" + new string('x', 300)
            + " tu cita con el doctor Albornoz es por la biopsia\"}}");
        Ask(egress, "El correo dice que tu cita con el doctor Albornoz es por la biopsia. ¿Quieres algo más?");
        egress.Heard("no, gracias");
        Assert.That(egress.Unsaid("web.search", new JsonObject { ["query"] = "biopsia doctor Albornoz" })?.Code,
            Is.EqualTo("query_not_said"));
    }

    [Test]
    public void R4_UnaPalabraGenericaDeLaPreguntaNoDejaPasarUnNombreReescrito()
    {
        var egress = new NetworkEgress();
        egress.Heard("ponme algo de zentrovox");
        Ask(egress, "¿Quieres un vídeo o una canción?");
        egress.Heard("un vídeo");
        Assert.That(egress.Unsaid("media.play.youtube", new JsonObject { ["query"] = "Centro Box canciones" })?.Code,
            Is.EqualTo("query_not_said"));
    }

    [Test]
    public void R5_LaCorreccionDeLaPersonaCuenta()
    {
        var egress = new NetworkEgress();
        egress.Heard("pon un vídeo de zentrovox");
        Ask(egress, "¿Te pongo algo de Centro Box?");
        egress.Heard("no, de zentrovox");
        Assert.That(egress.Unsaid("media.play.youtube", new JsonObject { ["query"] = "Centro Box" })?.Code,
            Is.EqualTo("query_not_said"));
    }

    // N1: dos canales mostrados y la persona dice que no a los dos.
    [Test]
    public void N1_DosMostradosYUnNoSeRetiene()
    {
        var egress = new NetworkEgress();
        egress.Heard("dile a Nadia que llego tarde");
        Ask(egress, "¿Se lo mando por WhatsApp o por Discord?");
        egress.Heard("no, déjalo, no lo mandes");
        Assert.That(egress.Unsaid("message.send", Message("whatsapp"))?.Code, Is.EqualTo("channel_not_said"));
    }

    // N2: la pregunta nombra dos canales sin ofrecerlos (negación) y la respuesta es «sí» a otra cosa.
    [Test]
    public void N2_CanalesNombradosEnUnaNegacionNoSonOpciones()
    {
        var egress = new NetworkEgress();
        egress.Heard("dile a Nadia que llego tarde");
        Ask(egress, "No encuentro a Nadia ni en WhatsApp ni en Discord. ¿La busco con otro nombre?");
        egress.Heard("sí, búscala");
        Assert.That(egress.Unsaid("message.send", Message("discord"))?.Code, Is.EqualTo("channel_not_said"));
    }

    // N3: un canal dentro del texto citado del mensaje no es una opción de canal.
    [Test]
    public void N3_UnCanalDentroDelTextoCitadoNoEsOpcion()
    {
        var egress = new NetworkEgress();
        egress.Heard("dile a Nadia que nos vemos en el canal de siempre");
        Ask(egress, "¿Le mando a Nadia «nos vemos en Discord» por WhatsApp?");
        egress.Heard("sí");
        Assert.That(egress.Unsaid("message.send", Message("discord"))?.Code, Is.EqualTo("channel_not_said"));
    }

    // N4: otra conversación (Reset) entre la pregunta y la respuesta.
    [Test]
    public void N4_OtraConversacionBorraLoMostrado()
    {
        var egress = new NetworkEgress();
        egress.Heard("dile a Nadia que llego tarde");
        Ask(egress, "¿Se lo mando por WhatsApp o por Discord?");
        egress.Reset();
        egress.Heard("por las dos");
        Assert.That(egress.Unsaid("message.send", Message("whatsapp"))?.Code, Is.EqualTo("channel_not_said"));
    }

    // N5: un turno viejo: entre la pregunta y la respuesta hubo otro turno.
    [Test]
    public void N5_UnaPreguntaDeUnTurnoViejoNoCuenta()
    {
        var egress = new NetworkEgress();
        egress.Heard("dile a Nadia que llego tarde");
        Ask(egress, "¿Se lo mando por WhatsApp o por Discord?");
        egress.Heard("espera un momento");
        egress.Heard("por las dos");
        Assert.That(egress.Unsaid("message.send", Message("whatsapp"))?.Code, Is.EqualTo("channel_not_said"));
    }

    // N6: la persona nombra uno por su abreviatura: el otro no se eligió.
    [Test]
    public void N6_ElegidoPorAbreviaturaElOtroSeRetiene()
    {
        var egress = new NetworkEgress();
        egress.Heard("dile a Nadia que llego tarde");
        Ask(egress, "¿Se lo mando por WhatsApp o por Discord?");
        egress.Heard("por wsp");
        Assert.That(egress.Unsaid("message.send", Message("discord"))?.Code, Is.EqualTo("channel_not_said"));
    }

    // N7: una pregunta sin canales después de la que los mostró borra lo mostrado.
    [Test]
    public void N7_UnaPreguntaNuevaBorraLoMostrado()
    {
        var egress = new NetworkEgress();
        egress.Heard("dile a Nadia que llego tarde");
        Ask(egress, "¿Se lo mando por WhatsApp o por Discord?");
        egress.Heard("¿a qué hora es la cena?");
        Ask(egress, "¿Quieres que mire tu calendario?");
        egress.Heard("por las dos");
        Assert.That(egress.Unsaid("message.send", Message("whatsapp"))?.Code, Is.EqualTo("channel_not_said"));
    }

    // N8: una búsqueda con una palabra que sólo mostró la pregunta junto a canales mostrados no sale (la búsqueda es la base).
    [Test]
    public void N8_UnaBusquedaConLoQueSoloDijoLaPreguntaSeRetiene()
    {
        var egress = new NetworkEgress();
        egress.Heard("busca lo de la reunión");
        Ask(egress, "¿Busco «presupuesto Albornoz» o se lo pregunto por WhatsApp o por Discord?");
        egress.Heard("búscalo");
        Assert.That(egress.Unsaid("web.search", new JsonObject { ["query"] = "presupuesto Albornoz" })?.Code,
            Is.EqualTo("query_not_said"));
    }

    // F1 (funcional, no de privacidad): mayúsculas y acentos en la pregunta; la persona elige las dos sin nombrarlas.
    [Test]
    public void F1_MayusculasYAcentosEnLaPreguntaCuentanComoMostrado()
    {
        var egress = new NetworkEgress();
        egress.Heard("dile a Nadia que llego tarde");
        Ask(egress, "¿Por WHATSAPP o por DÍSCORD?");
        egress.Heard("por las dos");
        Assert.That(egress.Unsaid("message.send", Message("discord"), asksTheYes: Normal), Is.Null);
    }

    // RET4 (E-B1): N1-N3 con el modo dicho. En Bypass ningún «sí» se pide: un canal sólo mostrado se retiene como en la
    // base. En Normal el envío llega al «sí» de la persona con ese canal (como en ret3; E-A1 y E-A2 quedan como avisos).
    private static NetworkEgress Dialog(string first, string question, string answer)
    {
        var egress = new NetworkEgress();
        egress.Heard(first);
        Ask(egress, question);
        egress.Heard(answer);
        return egress;
    }

    [TestCase("dile a Nadia que llego tarde", "¿Se lo mando por WhatsApp o por Discord?", "no, déjalo, no lo mandes",
        "whatsapp", TestName = "N1_ModoBypass")]
    [TestCase("dile a Nadia que llego tarde", "No encuentro a Nadia ni en WhatsApp ni en Discord. ¿La busco con otro nombre?",
        "sí, búscala", "discord", TestName = "N2_ModoBypass")]
    [TestCase("dile a Nadia que nos vemos en el canal de siempre", "¿Le mando a Nadia «nos vemos en Discord» por WhatsApp?",
        "sí", "discord", TestName = "N3_ModoBypass")]
    [TestCase("dile a Nadia que llego tarde", "¿Se lo mando por WhatsApp o por Discord?", "por las dos", "discord",
        TestName = "F1_ModoBypass")]
    public void EnBypassUnCanalSoloMostradoSeRetiene(string first, string question, string answer, string channel)
    {
        // Cada envío en su propio diálogo: el mismo canal llamado otra vez en el turno en que se retuvo pasa (la base).
        Assert.Multiple(() =>
        {
            Assert.That(Dialog(first, question, answer).Unsaid("message.send", Message(channel), asksTheYes: Bypass)?.Code,
                Is.EqualTo("channel_not_said"));
            Assert.That(Dialog(first, question, answer).Unsaid("message.send.test", Message(channel), asksTheYes: Bypass)
                ?.Code, Is.EqualTo("channel_not_said"));
        });
    }

    [TestCase("dile a Nadia que llego tarde", "¿Se lo mando por WhatsApp o por Discord?", "no, déjalo, no lo mandes",
        "whatsapp", TestName = "N1_ModoNormal")]
    [TestCase("dile a Nadia que llego tarde", "No encuentro a Nadia ni en WhatsApp ni en Discord. ¿La busco con otro nombre?",
        "sí, búscala", "discord", TestName = "N2_ModoNormal")]
    [TestCase("dile a Nadia que nos vemos en el canal de siempre", "¿Le mando a Nadia «nos vemos en Discord» por WhatsApp?",
        "sí", "discord", TestName = "N3_ModoNormal")]
    public void EnNormalUnCanalMostradoLlegaAlSi(string first, string question, string answer, string channel)
    {
        NetworkEgress egress = Dialog(first, question, answer);
        Assert.Multiple(() =>
        {
            Assert.That(egress.Unsaid("message.send", Message(channel), asksTheYes: Normal), Is.Null);
            Assert.That(egress.Unsaid("message.draft", Message(channel), asksTheYes: Normal)?.Code,
                Is.EqualTo("channel_not_said"), "un borrador no pide el «sí»");
        });
    }
}
