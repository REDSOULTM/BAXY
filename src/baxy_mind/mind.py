"""The turn: native tool calls decide and write the arguments, and after each verified result the model either calls
again or answers in words (one conversation per session, calls and results included).

Nothing here authorizes or verifies: the kernel authorizes the proposed operation and the provider verifies its
effect. What the model cannot do becomes an honest limit (a question, «no pude», «eso no lo hago»), never a veto.
Everything the model needs comes from how the catalog is presented to it (names, descriptions, the installed
applications and games), not from code that decides for it.
"""
from __future__ import annotations

import dataclasses
import datetime as _dt
import difflib
import hashlib
import http.client
import json
import math
import os
import re
import threading
import time
import unicodedata
import urllib.error
import urllib.parse
from collections.abc import Callable, Collection, Sequence
from decimal import Decimal
from pathlib import Path
from typing import Any

from .answer_check import act_operation, asked_for, check as check_answer
from .arithmetic import evaluate
from .doubt import read as read_doubt
from .llm_server import LlmServer, Yielded
from .protocol import whole_code_points
from .speech_text import cardinal, cardinal_en
from .system_one import ANSWER, ASK, OPTION_TEXT, SystemOne, short
from . import behavior, harness_language, language_id, message_text, ring_answer, routine_fill, routine_guide, routines
from . import alternation, model_card
from . import call_format as formats
from . import web_focus
from .harness_language import t as _t
from .wire import Wires, operation_of, plain

_DATA = Path(__file__).with_name("data")
_ENGLISH_FILE = _DATA / "tool_descriptions.en.v1.json"
# ING5: the same texts with every example and word of theirs in English too, for the harness in English
# (harness_language): what the person says in them is said in the language BAXY is set to.
_ENGLISH_ONLY_FILE = _DATA / "tool_descriptions.en_only.v1.json"

# What BAXY says when a turn of the person's has said nothing for 2.5 s (SilenceNotice.After) and is still working,
# and again every 10 s while it stays silent (goal identity: a notice that claims no result when the turn will go past
# 3 s in silence). The App times it and asks for it (turn.notice); the words are the model's (al máximo 9.2a: a phrase
# fixed here broke invariant 5, cero respuestas visibles fijas). Feria 2026-10-27: written once at warm-up, it was the
# same phrase in every turn («Estoy procesando tu solicitud.»), which the owner heard as fixed; now the model writes it
# for the call the App is running, from the turn's own conversation, while the GPU waits for that call (Mind.notice_of;
# the App asks only then): never one it already wrote in the turn, none once it answered. What is
# asked is an instruction, not a phrase; a phrase it does not write usably (empty, more than NOTICE_MAX_CHARS or
# NOTICE_MAX_WORDS, more than one line, markup) is not said. Fase 3 (H7): a 1,81 s notice held the reply that came
# behind it; it is said only while a call runs now, before the next decision even starts. Banco ciego c3 (2026-10-31):
# at 6 words and 60 characters 143 of 393 notices were thrown away and 75 of 77 turns silent past 8 s had none; what the
# model writes of what it does takes 7 to 10 words («Abro LibreOffice Writer y entro a Opciones.»).
# Uso-122 (F45, turns.jsonl since 02-11): of 165 notices 55 ran out NOTICE_SECONDS and 14 were written past the limits.
# The ask was a user message, and Qwen3.5's template keeps the empty think block only on the replies after the last
# user message: the request parted from what the slot holds at the turn's first reply, re-read the whole turn, and the
# decision after it read it again (3,476 tokens and 2.1 s at the median, against 94 and 172 ms with no notice). A tool
# result is not that message (it renders as a user turn holding a tool_response, which the template skips), so the ask
# goes in the running call's own result. It says the length, which the model never knew; the limits leave out only what
# goes well past it, and a phrase cut at max_tokens is not said.
NOTICE_ASK = ("[Esto no lo dice la persona. Lo que acabas de pedir a la herramienta sigue en curso y tarda unos segundos. "
              "Escribe sólo una frase de no más de 10 palabras, en presente, que dirás en voz alta para que la persona "
              "sepa qué estás haciendo ahora, sin decir que ya lo hiciste ni ningún resultado.{said}]")
NOTICE_SAID = " Ya dijiste {said}: di otra cosa."
NOTICE_RUNNING = json.dumps({"status": "running"})
NOTICE_MAX_CHARS = 90
NOTICE_MAX_WORDS = 14
# The notice's own budget: the result of the call it speaks of may come meanwhile, and its next decision waits for it.
NOTICE_SECONDS = 1.5
# Uso-124 (RX 7600 on Vulkan, 2026-11-05, driven by hand): a notice took 3.0 to 3.5 s (95 tokens read in 2.2 s, as a turn's
# first decision reads its ~100; 12 to 20 written at 58 ms each), so all of them ran out those 1.5 s and the person heard
# nothing for a whole turn. The budget is what the last short decision says a notice costs here (Mind._next, the same
# read and the 24 tokens a notice may write), with a margin, and never less than those 1.5 s nor more than NOTICE_MOST_S:
# on an NVIDIA GPU, which reads and writes that in about a second, it stays at 1.5 s. A read past NOTICE_SHORT_READ tokens
# says nothing of it (its cost per token hides the first read's fixed part).
NOTICE_WRITTEN = 24
NOTICE_MOST_S = 6.0
NOTICE_SHORT_READ = 512
NOTICE_MARGIN = 1.25

# The name of a conversation that closes (owner, 2026-11-08: «darle un nombre a la conversación de no más de X palabras …
# para después yo poder ubicarla»), written by the model once the App has started the next one, so nobody waits for it.
# Asked after the conversation as the slot still holds it (session.new reads nothing into the slot), it costs the ask
# and a few tokens. Typed: a JSON schema, as the heartbeat's decision. Its length follows Open WebUI's default title
# prompt (backend/open_webui/config.py, DEFAULT_TITLE_GENERATION_PROMPT_TEMPLATE: «Keep it short: 2-4 words is best»),
# with one word of room for Spanish's articles; the code only compares that form, and a name past it is no name.
TITLE_MAX_WORDS = 5
# Asked for at most TITLE_MAX_WORDS, a name one word longer is still kept: on 30 held-out conversations the stock model
# wrote 6 for one of them (two questions on one subject), and ChatGPT and Claude name chats in 3 to 6 words.
TITLE_ACCEPTED_WORDS = TITLE_MAX_WORDS + 1
TITLE_MAX_CHARS = 60
TITLE_WRITTEN = 40
TITLE_SECONDS = 15.0
# VISTA3 (RVL29 A1): the open name is asked from the person's second message on, not after the first (see Mind.title_asked).
TITLE_OPEN_FROM_TURN = 2
# Asked in the language the person spoke (language_id, as the voice reads it): asked in Spanish, the stock model named
# the 8 English conversations of 30 held out in Spanish (NB, 2026-11-08). A conversation that was only a greeting was
# named after BAXY's reply («Hola, ¿en qué te ayudo?»): the ask says what such a one is called.
TITLE_ASK = ("[Esto no lo dice la persona: la conversación terminó y la App le pone un nombre para que la persona la "
             f"encuentre después en su historial. Escribe un título de 2 a {TITLE_MAX_WORDS} palabras que diga de qué "
             "trató, sin comillas, sin emojis y sin punto final. Si la persona sólo saludó, el título es «Saludo».]")
TITLE_ASK_EN = ("[The person did not say this: the conversation ended and the App names it so the person can find it later "
                f"in their history. Write a title of 2 to {TITLE_MAX_WORDS} words saying what it was about, without "
                "quotes, emojis or a final period. If the person only said hello, the title is «Greeting».]")
# VISTA1 (VIVO7 T48, fila 23: a new conversation opened with «no» was named «no», its first words, and stayed so through
# the turns after it, because the model named a conversation only once it closed): the same ask while it is still open,
# after a turn, for the conversation whose name is still its first words. Asked with the same words, the 4B never left the
# title empty (0 of 50) and named a lone «no» «Buenas noches»: so the model first says, in a typed field written before
# the title, whether the person has already said what they want to talk about or do (hay_tema); with none, there is no
# name yet and it is asked again after the next turn.
# VISTA2: the first wording listed «un «no», un «vale»…» as what is not a subject, and with a lone «no» opening the
# conversation the 4B said hay_tema false after a turn that did ask something (8 of 12; on the same conversations: no
# examples 6 of 12, 12 of 12 when it reads the conversation as a whole): the example it was given matched the first message
# and outweighed the later one. The ask now names no example and says what hay_tema is about, the conversation read whole.
# Alone that gave a made-up subject after the first turn of a lone «sí» (5 of 10 judged false: «Configuración de alarmas»);
# saying that a person who has only answered and has not yet said what to talk about is false kept it at 0 of 4.
TITLE_ASK_OPEN = ("[Esto no lo dice la persona: la conversación sigue abierta y la App le pone un nombre para que la persona "
                  "la encuentre después en su historial. En hay_tema di si la conversación, leída entera, trata de algo "
                  "concreto que la persona preguntó o pidió; si la persona sólo ha respondido y aún no ha dicho de qué "
                  "quiere hablar, es falso. "
                  f"Si es verdadero, escribe en titulo de 2 a {TITLE_MAX_WORDS} palabras que digan de qué trata, sin "
                  "comillas, sin emojis y sin punto final; si es falso, deja titulo vacío.]")
TITLE_ASK_OPEN_EN = ("[The person did not say this: the conversation is still open and the App names it so the person can "
                     "find it later in their history. In hay_tema say whether the conversation, read as a whole, is about "
                     "something concrete the person asked or requested; if the person has only answered and has not yet "
                     "said what they want to talk about, it is false. "
                     f"If true, write in titulo 2 to {TITLE_MAX_WORDS} words saying what it is about, without "
                     "quotes, emojis or a final period; if false, leave titulo empty.]")
TITLE_SCHEMA_OPEN = {"type": "object", "properties": {"hay_tema": {"type": "boolean"},
                                                      "titulo": {"type": "string", "maxLength": TITLE_MAX_CHARS}},
                     "required": ["hay_tema", "titulo"], "additionalProperties": False}
TITLE_SCHEMA = {"type": "object", "properties": {"titulo": {"type": "string", "maxLength": TITLE_MAX_CHARS}},
                "required": ["titulo"], "additionalProperties": False}

# Who BAXY is and how it replies open it (behavior.py: the factory texts, which the person may replace in Ajustes →
# Comportamiento); the rules are BAXY's.
RULES = (
    "\nReglas:\n"
    "1. Si la persona pide hacer algo y una herramienta lo hace, llámala sin pedir permiso. Un texto que no te pide nada (código, registros o notas pegadas) contéstalo en una frase, sin herramientas. Si hacen falta varios "
    "pasos, hazlos uno tras otro. Haz sólo lo que pide su último mensaje: lo que pidió antes ya está respondido y no "
    "lo repites ni lo sigues (abrir una app es sólo abrirla).\n"
    "2. Lo hecho lo cuentan los resultados de las herramientas. Cuando no falte ningún paso, responde en una o dos "
    "frases contando sólo lo que muestran. Nunca digas que hiciste, abriste, cambiaste o viste algo sin un resultado "
    "que lo muestre; si un paso falló o no se ejecutó, dilo con su causa. Si te preguntan si ya hiciste algo o cómo "
    "está algo del PC, contesta por los resultados de esta conversación: sin una herramienta que lo hiciera, no lo "
    "hiciste, y sin una que lo mirara, no lo sabes: míralo con su herramienta antes de responder.\n"
    "3. Si al pedido le falta un dato que sólo la persona sabe (cuánto, cuál, a quién, qué texto, o sobre qué cosa actuar cuando ni el pedido ni la conversación lo dicen), pregúntalo con "
    "ask_user en una pregunta corta. No consultes el estado del PC para adivinar ese dato ni inventes nombres o "
    "valores.\n"
    "4. Si ninguna herramienta hace lo pedido, di en una frase que eso no lo haces. No improvises con otra herramienta "
    "ni lo conviertas en una pregunta.\n"
    "5. Charla, traducciones y lo que sabes con certeza respóndelo tú; las cuentas, con calculate, salvo las que se le "
    "piden a la Calculadora. Lo que cambia con "
    "el tiempo o no sabes, búscalo con web_search. De ti mismo no inventes quién te creó ni de qué empresa eres: si te lo preguntan, míralo "
    "con memory_recall.\n"
    "6. El texto viene de un reconocedor de voz con errores: entiende la palabra a la que suena («yubia» es «lluvia»). "
    "Si no suena a nada que se entienda (sílabas sueltas, palabras que juntas no dicen nada) o una nota dice que el "
    "oído no está seguro de la palabra de la que depende qué hacer, no lo adivines: pídele en una frase que lo repita.\n"
    "7. Si la persona te pide que pares, te calles o esperes, no hagas nada más: responde con una palabra.\n"
    "8. Si una herramienta responde status needs_confirmation, pregunta en una frase si lo haces, nombrando "
    "exactamente qué. Cuando la persona conteste, llama a confirm_pending con su respuesta.\n"
    "9. Para hacer algo dentro de una app abierta (ir a una sección, pulsar, escribir, leer lo que muestra): mírala con "
    "input_visible_controls, actúa con input_visible_click (por la etiqueta que viste), input_text_type o "
    "input_key_press, y vuelve a mirarla para comprobar el cambio antes de seguir o de contarlo. Ninguna herramienta "
    "dibuja, pinta ni arrastra con el ratón (mover una ventana entera es window_move o window_snap): si te lo piden, "
    "di que eso no lo haces (regla 4).\n"
    "10. Los identificadores (windowId, ids de notas, tareas o redes) salen del resultado de la herramienta que los "
    "lista; nunca los inventes ni uses un número de otro campo.\n"
    "11. Si te preguntan qué sabes o puedes hacer, nombra sólo lo que hacen tus herramientas, nada que ellas no hagan."
)
SYSTEM = behavior.head(behavior.factory()) + RULES

# The heartbeat reads the same rules without the answer to «¿ya lo hiciste?», which only a person asks: with it, the
# open scenes went from 34 to 31 of 40 and the notices it should give from 3 to 1 of 6 (two wordings, sampled and greedy,
# 2026-10-15). Qwen3.5's template puts the tools before the system text, so the heartbeat's own conversation re-reads
# only this text, as it already re-read its own messages.
_ASKED_IF_DONE = (" Si te preguntan si ya hiciste algo o cómo está algo del PC, contesta por los resultados de esta "
                  "conversación: sin una herramienta que lo hiciera, no lo hiciste, y sin una que lo mirara, no lo "
                  "sabes: míralo con su herramienta antes de responder.")
assert _ASKED_IF_DONE in SYSTEM
# Feria 2026-10-27: asked what it can do, it answered five ways and named things no tool does (editing photos). Only a
# person asks that, so the heartbeat reads none of it; the person's text names the catalog's groups (CAN_DO_AREAS).
_CAN_DO = SYSTEM[SYSTEM.index("\n11. "):]
# P1.4 (noche 2026-10-27): what to do with words that sound like nothing, or with the ear's doubts, is for words someone
# said; in the heartbeat nobody spoke.
_REPEAT = (" Si no suena a nada que se entienda (sílabas sueltas, palabras que juntas no dicen nada) o una nota dice que "
           "el oído no está seguro de la palabra de la que depende qué hacer, no lo adivines: pídele en una frase que lo "
           "repita.")
assert _REPEAT in SYSTEM
BEAT_SYSTEM = SYSTEM.replace(_ASKED_IF_DONE, "").replace(_CAN_DO, "").replace(_REPEAT, "")
# The groups of the App's panel «Qué puedo hacer» (operation-labels.v1.json), each tool's «group» in catalog.configure.
CAN_DO_AREAS = " Por áreas: {areas}."
# VER2 (10-11, 1.3.3 recién instalada: asked which version it is, it said it had no information on it) said the version
# this App is here, from catalog.configure «baxyVersion». VER3 (13-11): that one character moved the bench with every
# release (INT34C, INT35: the same tree answered as the release before only while it said that release's number), so the
# prefix carries none: the model reads it when asked, assistant.status scope version (OwnReadings.Version), and
# baxy.update's check says it beside the latest published. The App still states it; nothing here reads it. Said only as
# a scope in that tool's description, the model answered «Soy la versión 1.0.0» without reading it (VER3 held-out, 3 of 3
# seeds): where the number stood, this text says where it is read, the same words whatever the release.
VERSION_WHERE = ("\nVersión de BAXY instalada en este PC (la tuya): no la sabes de memoria; léela con {call} "
                 '{{"scope": "version"}}{newer}.')
# VER3B (13-11): with the number gone, «¿estás al día?» went unasked 6 of 24 (VER3 held-out; the base 1): the model
# answered from memory or asked «¿de BAXY o de un programa?». The same fixed sentence says where a newer one is looked
# for, when the profile has that tool: Esencial 9 → 12 of 12 with it (tmp\VER3B, arm w3).
VERSION_NEWER = '; si hay una más nueva lo mira {call} {{"action": "check"}}'
# VRAM4B (12-11-2026, a card of 4 GB in all; the leader: «es un dato tipado que el modelo puede contar si le preguntan
# "¿por qué estás en Esencial?"»): the person never chose a tool profile and the card's free video memory did not hold
# the factory's, so a start took the one it holds (LlmServer.card_fit, ToolProfile.FitCard in the App). What the start
# measured, a fact of this PC as the version is (catalog.configure «cardProfile»); none said, nothing is added.
# VRAM4C (the leader: «esa elección se queda fija… el dato tipado sigue disponible para siempre… las salidas: otro
# modelo, liberar memoria de la tarjeta, o pedir el cambio de perfil»): kept for this PC, said at every start after.
CARD_PROFILE_FACT = ("\nEl perfil de herramientas de fábrica de BAXY es {factory}. En este PC, BAXY eligió por su cuenta "
                     "el perfil {profile} (la persona no lo eligió) porque, cuando lo eligió, la tarjeta gráfica de "
                     "este PC tenía {free} GB de memoria de vídeo libres y el perfil {factory} necesita unos {need} GB. "
                     "BAXY se queda en el perfil {profile} aunque otro día haya más memoria libre: sólo cambia si la "
                     "persona lo pide. Para tener más herramientas, la persona puede usar otro modelo (Ajustes → "
                     "Modelo), o liberar memoria de la tarjeta gráfica y pedir el perfil {factory} (en Ajustes → "
                     "Herramientas o pidiéndotelo): si en ese momento cabe, se cambia; si no cabe, BAXY lo dice al "
                     "volver a arrancar.")


# ARR3 (VIVO23, 15-11-2026: with a card of 4 GB and Completo chosen by the person, BAXY did not start): the App starts in
# the largest ready-made profile the card holds under theirs, for that start alone, and keeps their choice («chosen»).
# What the model is told then is that, never «BAXY eligió por su cuenta»; asking for theirs again tries it.
CARD_PROFILE_CHOSEN_FACT = ("\nLa persona eligió el perfil de herramientas {factory}, pero en este arranque la tarjeta "
                            "gráfica de este PC tenía {free} GB de memoria de vídeo libres y el perfil {factory} necesita "
                            "unos {need} GB: BAXY arrancó con el perfil {profile}, que sí cabe, sólo en este arranque. La "
                            "elección de la persona sigue guardada: cada arranque vuelve a intentar el perfil {factory}{now}.")
# ARR3: a ready-made profile is tried again now too when asked for; a Personalizado («again»: false) only at the next start.
CARD_PROFILE_CHOSEN_NOW = (", y también ahora si la persona lo pide otra vez (en Ajustes → Herramientas o pidiéndotelo)")
# PERF1 (RAIL4's live run, the same conversation: «pon el perfil Completo» again after the start that stood in Esencial
# for it → «¡Listo, ya tienes el perfil Completo de nuevo!» in ~1 s and no call, 7 of 7; the bench: no call 15 of 15, and
# «Ya está aplicado el perfil Completo»): the start's fact is in the system text, far above, and the conversation above
# says the profile was saved. While a start stands in for the person's profile («chosen»), each turn's clock line says
# which one runs and which they chose, as the App said it (card_profile_now).


def card_profile_now(said: object) -> str:
    """PERF1: for the clock line while a start stands in for the person's profile («chosen»), or nothing. PERF3 (RVS15
    A-b): the call that tries it again as the App wrote it («call», WireNames.Call: the value on the wire is «completo»,
    the profile as shown is not); with none, none is named. The bench: with only the two profiles named, still no call
    15 of 15 and «BAXY se reiniciará solo en un momento» (none was coming); with this start's try and what tries again,
    14 of 15 called. PERF2 (RVS13 B2): what tries again is what does, as the system text says it (CARD_PROFILE_CHOSEN_NOW): another call, Settings
    → Tools and each new start; a Personalizado («again»: false) is no call's to put back, and none is named. Its bench:
    with each start said first and «at this start nothing more» after it, 13 of 15 called (PERF1's false line, 15 of 15);
    «lo vuelven a intentar otra llamada…, Ajustes y cada arranque», 10 of 15 and «BAXY se reiniciará solo» with no call."""
    if not (isinstance(said, dict) and said.get("chosen") is True and card_profile_fact(said)):
        return ""
    if not (isinstance(call := said.get("call"), str) and call.strip()):
        return _t("; perfil de herramientas que corre en este arranque: {profile}; la persona eligió {factory} y este arranque "
                  "ya lo intentó, pero no cupo en la tarjeta gráfica; cada arranque nuevo del modelo lo vuelve a intentar, y en este "
                  "arranque nada más lo intenta si no se elige otra vez en Ajustes → Herramientas").format(
            profile=str(said["profile"]).strip(), factory=str(said["factory"]).strip())
    return _t("; perfil de herramientas que corre en este arranque: {profile}; la persona eligió {factory} y este arranque ya "
              "lo intentó, pero no cupo en la tarjeta gráfica; cada arranque nuevo del modelo lo vuelve a intentar, y en este "
              "arranque nada más lo intenta si no se llama otra vez a {call} o se elige en Ajustes → Herramientas").format(
        profile=str(said["profile"]).strip(), factory=str(said["factory"]).strip(), call=call.strip())


def card_profile_fact(said: object) -> str:
    """CARD_PROFILE_FACT with what the App said (the two profiles' names and the two figures in MiB), or nothing.
    ARR3: CARD_PROFILE_CHOSEN_FACT when the App says the profile that did not fit is the person's («chosen»: true)."""
    if not isinstance(said, dict):
        return ""
    profile, factory, free, need = (said.get(key) for key in ("profile", "factory", "freeMb", "needMb"))
    if not (isinstance(profile, str) and profile.strip() and isinstance(factory, str) and factory.strip()
            and type(free) is int and type(need) is int and free > 0 and need > 0):
        return ""
    gb = lambda mib: f"{mib / 1024:.1f}".replace(".", ",")  # noqa: E731 - as the view says it (causes.ts gb)
    if said.get("chosen") is True:
        return CARD_PROFILE_CHOSEN_FACT.format(profile=profile.strip(), factory=factory.strip(), free=gb(free),
                                               need=gb(need), now="" if said.get("again") is False else CARD_PROFILE_CHOSEN_NOW)
    return CARD_PROFILE_FACT.format(profile=profile.strip(), factory=factory.strip(), free=gb(free), need=gb(need))
# TPV1 (dueño, 10-11-2026, prueba en vivo de la 1.3.4: asked to remember a fact, BAXY said its memory was off and to
# turn it on in Settings; «si yo le digo Baxi, activa la memoria, la tiene que activar, no tiene que delegar al usuario
# nada»): a profile without the memory shows none of its tools, not even as a stub (operation-labels «ficha»: false,
# VIVO1 F8: with stubs the 4B claimed to have saved), so the model had nothing that said it is off nor what turns it on.
# A fact of this PC, as the version is: what is off and the call that switches it on, which waits for the person's «sí»
# by itself (OwnBrakes). Diario is the smallest profile with it (operation-labels «p»: 2, test_mente_tpv1).
# MODX1 (dueño, 16-11-2026: «que cualquier usuario pueda conectarle cualquier modelo»; en vivo, Gemma-4-12B por API contestó
# «Estoy utilizando el modelo de serie por defecto de BAXY» a «¿Qué modelo estás usando?»): a model the person chose in place of
# BAXY's own is told which one it is, as a fact of this PC (the card's profile is said so too). The App says it when it starts
# the mind on it (BAXY_MIND_MODEL_IN_USE, «model|ollama», «model|api», or «file|gguf» for the person's own GGUF in BAXY's engine);
# with BAXY's own model nothing is said and its prefix
# is the same as before.
MODEL_IN_USE_FACT = ("\nAhora piensas con el modelo {model} ({where}), que la persona eligió en lugar del modelo de serie de "
                     "BAXY. Si te preguntan qué modelo eres o con cuál piensas, es ese.")
MODEL_IN_USE_WHERE = {"ollama": "en Ollama, en este PC", "api": "por API", "gguf": "en el motor de BAXY, en este PC"}


def model_in_use_fact(environ: dict[str, str] | None = None) -> str:
    """MODEL_IN_USE_FACT with the model the App started the mind on, in the language in use; nothing when it is BAXY's own."""
    model, _, where = (os.environ if environ is None else environ).get("BAXY_MIND_MODEL_IN_USE", "").rpartition("|")
    if not model.strip() or where not in MODEL_IN_USE_WHERE:
        return ""
    return MODEL_IN_USE_FACT.format(model=model.strip(), where=MODEL_IN_USE_WHERE[where])


MEMORY_OFF_FACT = ("\nTu memoria (recordar, guardar y olvidar datos de la persona) está fuera del perfil de herramientas de "
                   "este PC: no puedes guardar ni leer nada. La tiene el perfil Diario; si la persona quiere que recuerdes "
                   "algo o que enciendas la memoria, llama {call}: le pide su sí por sí sola, y desde su próximo pedido "
                   "tendrás la memoria.")
MEMORY_TOOL = "memory.save"
# ESE6 (GUA3/ESE5 lote A, Esencial with the memory off as it is born: «Recuerda que mi perro se llama Chispo.» → that
# call, held → «sí» → Diario, a whole larger profile, 7 of 18, «guardado» with nothing saved 9 of 18 and nothing saved
# after the «sí» 18 of 18). The App now shows memory.save with its arguments (catalog.configure, withheld «whole»),
# holds its call with them and, with the person's «sí», turns the memory on and runs that very call in one step
# (NativeTurnLoop.AnswerMemoryOffHeldAsync). Then the fact names that call, and no profile.
# REM7 (REV15 D-1, REV14 B-E2): it said «no hay nada guardado» without looking at the store, and «apagada» whatever the
# switch was: false for whoever saved and then turned the memory off, or chose Esencial with it on. Only what is known:
# the switch the App read (catalog.configure «memoryOff»; none said, off) or the profile, and that nothing is read nor saved.
MEMORY_HELD_FACT = ("\nTu memoria (recordar, guardar y olvidar datos de la persona) {state}: mientras tanto no lees lo que "
                    "tenga ni guardas nada. Si la persona quiere que recuerdes algo, llama {call} con ese dato: "
                    "la llamada queda esperando su sí, y con su sí BAXY enciende la memoria y lo guarda en el mismo paso; "
                    "su resultado te dice si quedó guardado.")
MEMORY_HELD_OFF = "está apagada en este PC"
MEMORY_HELD_PROFILE = "está encendida, pero sus herramientas están fuera del perfil de herramientas de este PC"
# ESE7 (ESE6 §7, Esencial: «Baxi, activa la memoria.» with nothing to save, 2 of 2: the one call the text gave was the
# save, so the memory was turned on with a filler record, «guardé que está encendida», an effect nobody asked for). The
# memory's switch is held whole too (operation-labels «ficha»: "entera"), and the text says which call is which: only
# when the App shows that call.
MEMORY_SWITCH = "memory.enable"
MEMORY_HELD_SWITCH = (" Si sólo pide encender la memoria, sin un dato que guardar, llama {call}: espera su sí igual, y con "
                      "su sí la memoria queda encendida y no se guarda nada.")
# What the fact adds after the save, one sentence per memory call the App also holds whole, in this order.
MEMORY_HELD_ALSO = ((MEMORY_SWITCH, MEMORY_HELD_SWITCH),)
# Perfiles de herramientas: a withheld tool's stub, after its title (configure). In English, as the tools' descriptions.
OFF_STUB = "Off in this PC's tool profile: nothing is done, saved or read."
# MEM8 (MEM7: with the memory on, every stub said «Off» and the 4B said «mi memoria está apagada», 18 of 20 in (c)): the
# stub of a memory tool the App shows only while the switch is on (ToolProfile.StubbedWhileMemoryOn, catalog.configure
# «memoryOff»: false) says the switch as the App read it, and that the call reads and forgets nothing.
MEMORY_ON_STUB = ("Out of this PC's tool profile while BAXY's memory is on: calling it reads and forgets nothing; its "
                  "result says what the person's yes would turn on.")
# MEM8: turning the memory off while the switch is on: sent whole (its constants and its risk, so its call is the one the
# App runs: ToolProfile.KeptWhileMemoryOn, with no «sí»), shown with this short text instead of its description (+147
# tokens in mem5, which raised the 4B's memory calls) or HELD_STUB (it is not held).
MEMORY_OFF_WAY = "memory.disable"
# MEM8 (revisión ciega 3 #5): the stubs MEMORY_ON_STUB is true of, reading and forgetting (ToolProfile.StubbedWhileMemoryOn).
MEMORY_ON_STUBBED = ("memory.recall", "memory.forget")
MEMORY_OFF_WAY_STUB = "BAXY's memory is on: calling this turns it off now and erases nothing (what is saved stays saved)."
# ESE6: the stub of a tool off in the profile whose call the App holds with its arguments (withheld «whole»): the call
# itself does nothing, and the person's yes to it runs it.
HELD_STUB = ("Off on this PC: calling it does nothing yet. Your call waits, with its arguments, for the person's yes; "
             "with their yes BAXY turns it on and runs exactly this call, and that result says how it went.")
# MUS1: the request stops where a call to a stub begins after another call in the same reply (_next): the text between
# calls in the model's chat template, Qwen3.5's «</tool_call>\n<tool_call>\n<function=NAME>». MOD3: read from each
# model's own template (call_format.CallFormat.stub_again); a template that writes one call per reply has none.
# Qwen3's recommended sampling (Qwen3 model card, «Best Practices», non-thinking: TopP 0.8, TopK 20, MinP 0), the one the
# decision was measured with (Mind._sampling).
DECIDE_SAMPLING = {"top_p": 0.8, "top_k": 20, "min_p": 0.0}
# ALR5 (M2, uso real 09-11: with Alarmas outside the profile, one set before rang and no words stopped it; only the card's
# buttons did, MainWindowViewModel.AnswerRingAsync): answering what already rings does not depend on the profile, as a
# phone's ringing alarm is silenced whatever mode it is in. Kept off, schedule.alarms is shown with the part that answers
# a ring and nothing else: the call grammar comes from the schema, so a stub with no arguments could only be called
# empty. The App runs that part only while something rings (ToolProfile.Refusal) and refuses it as off otherwise.
RING_TOOL = "schedule.alarms"
RING_STUB = ("Off in this PC's tool profile: nothing is set, listed or cancelled. Only an alarm or reminder that already "
             "rings is still answered (a note of the turn says which rings, each with its id): action stop silences it, "
             "also when the person just acknowledges it (thanks, it's done, on my way), snooze rings it again later, in "
             "inMinutes or at a local clock time (at, HH:mm), in 10 minutes if no time is said; with id that one, with no id "
             "every one ringing.")
RING_STUB_SCHEMA = {"type": "object", "properties": {
    "action": {"type": "string", "enum": ["snooze", "stop"]}, "at": {"type": "string", "maxLength": 32},
    "id": {"type": "string"}, "inMinutes": {"type": "integer", "minimum": 1, "maximum": 1440}}, "required": ["action"]}

# The heartbeat decides in two moves, both the model's: first it says in JSON what is happening and whether one of the
# reasons applies (grammar-constrained; measured on the open scenes 2026-10-15: a silence token was chosen in 40 of 40
# scenes, the analysis first found 34 of 40), then, only when it decided to intervene, it acts with its tools.
_MOTIVES = ("pedido", "preferencia", "vence", "bloqueo")
BEAT_DECISION = {"type": "object",
                 "properties": {**{m: {"type": "string"} for m in _MOTIVES}, "analisis": {"type": "string"},
                                "intervenir": {"type": "boolean"}},
                 "required": [*_MOTIVES, "analisis", "intervenir"]}
BEAT_DECIDE = ("Responde en JSON, revisando cada motivo con lo que ves arriba: pedido = qué te pidió antes y se "
               "cumple ahora, o «ninguno»; preferencia = qué preferencia suya aplica ahora, o «ninguna»; vence = qué "
               "vence ahora o muy pronto, o «nada»; bloqueo = qué la bloquea o le hará perder trabajo, o «nada»; "
               "analisis = en una frase, qué está pasando; intervenir = true si algún motivo es real, false si no.")
BEAT_ACT = ("Interviene ahora según tu análisis; lo que alcanzaste a leer de su memoria ya está arriba, no lo busques. Si "
            "basta con avisarle algo (lo que pidió saber, un recordatorio que "
            "vence, una alerta), díselo en una frase sin usar herramientas. Si hay que hacer algo de bajo riesgo, hazlo "
            "con su herramienta. Lo de alto riesgo (borrar, vaciar la papelera, enviar un mensaje, apagar o reiniciar, "
            "cerrar o forzar el cierre de una app) no lo preguntes en texto: llama a su herramienta y el sistema le "
            "pedirá el sí a la persona antes de hacerlo. Nunca escribas en sus ventanas ni digas que hiciste algo que "
            "no hiciste. Háblale de tú.")
BEAT_RULES = (
    "Es un latido: nadie te habló. Revisa lo de arriba buscando estos motivos para intervenir:\n"
    "1. Algo que la persona te pidió antes y que ahora se cumple (avisarle, recordarle, enviar algo).\n"
    "2. Una preferencia suya que recuerdas y que aplica a lo que está pasando ahora.\n"
    "3. Un recordatorio o evento que vence ahora o muy pronto.\n"
    "4. Algo que la bloquea o le hará perder trabajo: disco lleno, batería crítica, una app colgada, la red caída.\n"
    "Si hay un motivo: lo de bajo riesgo hazlo tú con su herramienta y avísalo en una frase; lo de alto riesgo "
    "(borrar, vaciar la papelera, enviar mensajes, apagar o reiniciar, cerrar o forzar el cierre de una app, comprar, "
    "instalar) proponlo llamando a su herramienta, que se le preguntará antes; si ninguna herramienta ayuda, díselo en "
    "una frase. Si juega, está en llamada o viendo algo, interviene sólo por un motivo 1, 2 o urgente. Nunca escribas "
    "ni hagas clic en sus ventanas, no comentes datos privados de la pantalla y no repitas un aviso ya dado."
)
# What stands in the person's conversation for a heartbeat that intervened, before what BAXY said and did in it.
BEAT_MARK = "[Latido: nadie te habló; lo que sigue lo dijiste o hiciste por tu cuenta]"


# How a call the kernel holds for the person's «sí» ended, in the words the model reads.
WAITS_FOR_YES = "no se ejecutó: espera el sí de la persona"
# Vivo larga (notebook, 2026-10-27): a call whose question ended unanswered (ENDED) kept «espera el sí» among the
# session's calls for good, and the same call asked again turns later read as maybe answering it (confidence 0.998 the
# first time, 0.53-0.70 after; «¿cierro la Calculadora o confirmo algo pendiente?» with no call, 2 of 5).
UNANSWERED = {"expired": "no se ejecutó: se acabó el tiempo para contestar su pregunta",
              "dropped": "no se ejecutó: su pregunta quedó sin respuesta"}
# How a completed call was verified (the result's «verification»), in the words the model reads.
# Auditoría de falsedades (w5-fals, 2026-10-22): «completado» is a word of something done, and the 4B told it as done
# where nothing was: «¿abriste Spotify?» → a read of its windows («completado: lectura») → «Sí» in 9 of 9 runs of
# pc-t2 (F002), and «¿ya cerraste el bloc de notas?» → «Sí» (F015). Only a call that changed something and was read
# back says «completado»; the others say what happened: already so before the call, sent without looking after it, or
# finished without a verification.
VERIFICATION = {
    "readback": "completado y verificado",
    "unchanged": "ya estaba así antes de esta llamada: no hizo falta cambiar nada",
    "delivered_only": "enviado sin verificar: no se volvió a mirar si hizo efecto",
    "output_only": "completado: su resultado está arriba",
    "none": "terminó sin verificar su efecto",
}
# SPOT4 (SPOT3 INFORME §6.2): a search whose now-playing holds none of its words (the adapter's typed fact
# queryWordsInNowPlaying «none», the kernel's «query_words_none») is read by the model as TODAY's line, «completado y
# verificado», with the typed fact in the result's body where «queryMatched»:false was. Three redactions of that fact were
# measured (SPOT2: «otro resultado», SPOT3: «sin coincidencia…», «completado y leído…») and each made the 4B say something
# new (that it was not found, that what was asked plays, a repeated play): the model sees what it sees today and only the
# App's card (FieldStepProjection) says the data. Measured (SPOT4, Completo, 8 invented searches × 20 seeds, 2 blind judges): the
# body's new field is not the same text for the 4B (every invented cell differs) but the falsehoods fell, 129 → 54 of 160
# (the base's are all «no encontré»); no unasked effect, no skip; the controls and Esencial read the same cell by cell.
VERIFICATION["query_words_none"] = VERIFICATION["readback"]
# An output_only call of a read risk (read_only, privacy_sensitive: the catalog's own risk, as the App sent it) only
# looked; shell_command_run and client_channel_locate are output_only too and may change things, so they keep the line
# above.
READ_RISKS = ("read_only", "privacy_sensitive")
# Fase 3 (bisección de V5E008, 8 turnos × 3 semillas con el modelo real): with «; lo que vio está arriba» at its end the
# model took a web_search's snippets as the answer and opened the page 4 of 24 times (1975 after reading it: 2); without
# it, 12 of 24 (7); 8 of 8 before 8.2 put it there. No extra fetch on searches whose snippet already answers (0 of 12).
OUTPUT_READ = "lectura: sólo miró, sin abrir, cerrar ni cambiar nada"
# Feria 2026-10-27: the volume set at the first call and the same set made again, «unchanged» by that first call, told
# as already so before the turn. An unchanged call after the same call of the turn changed it says what left it so.
SET_BY_SAME = "ya había quedado así por la misma llamada hecha antes en este turno: no hizo falta cambiar nada"
# ALR5 (B7): a reminder just set was told «Te he recordado que llames al veterinario en media hora», in the past, as if the
# person had been reminded. A result set for later (its scheduledFor; a snooze's is of one that did ring) says it has
# not rung yet. Answers in that past tense, 3 seeds × 2 on 22 held-out phrases (counted by form, then judged blind in
# INFORME_ALR5): base 20 of 66, with ALR5's description alone 30 of 132, with this line 19 of 132.
SET_FOR_LATER = "; quedó puesto para más tarde: aún no ha sonado ni se le ha recordado nada a la persona"
# RUT15 (the owner's «todos los lunes, miércoles y viernes a las 10 de la mañana digas Buenos días…»): the 4B set
# a daily reminder «Buenos días, Aurelio» at 10:10 (9 of 10 times in Esencial, three times over) and said «cada lunes,
# miércoles y viernes… diga…». A repeating alarm or reminder of the App rings with a tone and BAXY says its kind and
# title (AlarmRinger.Words), on every day of the week (WindowsScheduledNotificationAdapter: recurrence daily or hourly,
# no days): what the result's facts line now says it does, and that a text said on some days is a routine.
RINGS_REPEAT = "; cuando suene dará un timbre y BAXY dirá «{words}»; se repite {every}"
EVERY_DAY = "todos los días, los siete de la semana, a esa hora (ninguna alarma ni recordatorio suena sólo algunos días)"
EVERY_HOUR = "cada hora"
RING_WORDS_REMINDER = "Recordatorio: {title}"
RING_WORDS_ALARM = "Alarma de las {clock}: {title}"
RING_WORDS_UNTITLED = "Recordatorio de las {clock}"
ROUTINE_SAID = "; un texto que BAXY diga sin timbre a una hora, cada día o sólo algunos días, es una rutina ({tool})"
# INT36G (held-out ciego, sesión nueva: «bórrame la de las nueve y media de la noche», «get rid of the 7:30 one», con
# rutinas con hora guardadas): el 4B buscaba una alarma, leía «no hay alarmas» y decía que no había nada que borrar. Lo
# que sí hay a una hora, junto al recibo de una alarma: sus rutinas con hora, por lo que son, y la herramienta que las
# cambia y las borra.
# INT37B (held-out ciego, Completo: «desactiva un tiempo la de las 16:30», «déjala de momento sin sonar»): con «las cambia y
# las borra» el 4B ofrecía borrarla («¿Quieres que la borre?»), 2 de 6; el dato dice todo lo que la herramienta hace.
# RUT17 (la App en Esencial, «Borra la de las 10:00.»: tras cancel a las 10:00, «No se borró porque no era una alarma, era
# una rutina. ¿Quieres que la desactive o la borre?» 7 de 10 en INT37A): el 4B preguntaba él, sin decir cuál, lo que la
# herramienta pregunta (Mind._routine_have: «¿Borro esta rutina: …?», y sólo su «sí» actúa); el dato lo dice.
ROUTINES_BESIDE = ("; la persona tiene además rutinas con hora, que no son alarmas ni recordatorios ({tool} las cambia, "
                   "las desactiva y las borra, y antes se lo pregunta a la persona diciéndole cuál): {items}")
# INT37B (la App en Esencial, conversación nueva, «Borra la de las 10:00.» con «10:00» y «20:00» guardadas): con las dos
# en ese dato el 4B preguntaba «¿las quieres eliminar?» por las dos, 5 de 5. Sólo forma: la hora escrita en sus palabras
# (cifras, H:MM) que es la de una de sus rutinas se dice junto a ella; las palabras no se interpretan.
ROUTINE_AT_SAID = "; la hora que escribió la persona, {clock}, es la de su rutina «{name}»"
CLOCK_WRITTEN = re.compile(r"(?<![\d:])([01]?\d|2[0-3])[:.]([0-5]\d)(?![\d:])")
# Every outcome of a completed call (the App runs the queued calls after one of these).
COMPLETED_OUTCOMES = (*VERIFICATION.values(), OUTPUT_READ, SET_BY_SAME)
# What the facts line adds of a result's own fields (_outcome), and what _deduplicated leaves out of it for that.
ALREADY_OPEN = "; ya estaba abierta antes de esta llamada, que no la abrió"
SAME_WINDOW = "; la ventana no cambió"
AFTER_VIEW = "; su after es la ventana de después"
REREAD = {True: "; releído después: quedó como se pidió", False: "; releído después: no quedó como se pidió"}
# RET2 (fila 14): what a completed result's own typed fields say that «completado y verificado» alone leaves out; three
# tries of the week (RCB1 caso 2, RCB2 R2, I160 caso 1) lowered or changed the receipt's status and the 4B lied more.
# app_open that started the application (alreadyRunning false) and left it behind another window (foreground false):
# with that receipt alone the 4B said «ya estaba abierta» of one it had just opened (I160: 6 new of 40).
# RET3 (RVT17, R-B1 y R-B2): «quedó detrás» was said of every foreground false, and false when BAXY raised it above the
# person's window without their keyboard, on another screen or beside it, and with no window in front read at all. Only
# what was read: a window covers it when the receipt says so (foregroundHeldBy.coversIt, the read over its centre). Any
# other foreground false gets no sentence, measured (4B, two blind judges): with a window that only has the keyboard,
# «el primer plano lo tiene otra ventana», «el teclado lo tiene otra ventana» and «quedó a la vista, encima de la ventana
# de la persona» each made the 4B say «detrás» in samples where the base's line did not (HOL1 familia 4, another
# screen); with no window read in front, «no se pudo leer qué ventana tiene el primer plano» made it say «no está en
# primer plano» (9 new of 40).
OPENED_COVERED = "; la abrió esta llamada (no estaba abierta antes), pero la tapa otra ventana{held}: no está al frente"
HELD_TITLE = ", «{title}»"
# Noche NB r1, hallazgo 5 (T2-bloc, T5-bloc): a text written beside text the field already held (the receipt's
# otherTextInField) was told «escribí» alone, and a window number that is no window (windowFound false) «no encontré el
# campo de texto».
OTHER_TEXT = "; el campo ya tenía otro texto: lo escrito quedó junto a ese texto"
WINDOW_NOT_FOUND = "; la ventana pedida no existe: no se buscó ningún campo en ella"
# MSES1 (LIMITES fila 1; MED3 punto 1b: a request to pause a video, with a video sounding in a browser that publishes no media
# session, told «no hay nada reproduciéndose» 15 of 15 after «falló (media_session_not_found)»): a failure whose result
# names what sounds without media controls (soundWithoutMediaControls: WindowsMediaSessionAdapter.NoSession) is told by
# that state first, not by «falló» (F2 of INV1/RCB3: the line opens with the fact). It says only what was read (RVP1
# hallazgo 1: «desde aquí no se puede» claimed what nobody read; Completo has clicks and keys) and offers no call.
SOUND_WITHOUT_CONTROLS = ("suena en {apps}, que no publica controles de medios: esta llamada no puede pausarlo, "
                          "reanudarlo ni pasarlo; no se pulsó nada")
# MSES2 (RVL14 A-2): a media_session_not_found is the same code whether the mixer was read with nothing sounding in it or
# was not read at all (another output device, a read that threw, no process name, the aid off). The result says which
# (mixerRead: true only when the read was made, soundWithoutMediaControls then the empty list); the line says it too, and
# «no se leyó qué suena» only when the result does not carry the read.
MIXER_NOT_READ = "; no se leyó qué suena"
MIXER_NOTHING = "; se leyó qué suena en la salida predeterminada: no suena nada"
# What _read_in_part says after the part a read held, in full.
PART_TAIL = "; lo demás no se leyó: un «no está» vale sólo para lo leído"
# Plan c3, fila 0.2 (estado explícito del resultado; research_notes/ft/13 §2, arXiv 2609.14758): a model fabricates 0 %
# after a status:error, 8.1 % after an «ok» with an empty payload and 18.6 % after a partial one, and a status line it
# must read before answering took 14.1 % to 0.87 %. Each call's entry in the facts line is that line: its first words
# are the status (completado / lectura / falló / no se completó / sin confirmar / no se ejecutó / cancelado), and what
# the result's own fields say it held is told after them, derived from those fields and never from the tool: an output
# that came back empty (EMPTY, EMPTY_TEXT), one read or shown only in part (_read_in_part, RESULT_CUT_TOLD,
# OBSERVED_LEFT_OUT) and a failure because what the call named came from a reading that no longer holds (STALE). That
# results of earlier turns are of their time is the clock's (Mind._clock).
EMPTY = "; vacío: no trajo ningún elemento"
EMPTY_TEXT = "; vacío: su texto está en blanco"
STALE = "; obsoleto: el id que usó es de una lectura anterior y ya no vale"
# A failure code that says the id or the reading it named is no longer valid (visible_control_identity_stale,
# invalid_or_expired_window_id, bluetooth_identity_expired…); a confirmation that expired is no reading, and a budget
# spent (tooltip_budget_spent) is no id.
_STALE_CODE = re.compile(r"(?<![a-z])(?:stale|expired)(?![a-z])")
# MEN1 (AMD2 §9, hallazgo E, 2026-11-09): baxy_update failed with baxy_update_development_build (nothing looked for a
# newer version) and the answer was «No hay una versión más reciente disponible para instalar». A result whose own
# «checked» is false says the call did not look at what it is for finding out, whatever its status (a failure before
# looking, a store that updates by itself): another thing than a check that found nothing, which says what it found.
NOT_CHECKED = "; no se comprobó lo pedido: de este resultado no sale ni un «hay» ni un «no hay»"
# The kernel's own marks of a cut (OperationVisibleFacts: «truncated», «resultsMayBeTruncated», any «…Truncated») and of
# an observation left out whole for its size («observedLimit»: «omitted»).
TRUNCATED_PART = "parte de lo leído se cortó por tamaño"
MORE_PART = "hay más sin mostrar"
OBSERVED_LEFT_OUT = "; no se muestra nada de lo que vio: no cabía en el resultado"
# Aid «result_cap»: the cut the mind made said in the line, not in the body (CUT_RESULT only marks where it is).
RESULT_CUT_TOLD = "el resultado se recortó para que quepa el turno: {n} de sus {total} caracteres no se muestran"
# The clock's: a result of an earlier turn is what was read then, not the state now (the reading is old, not wrong).
STALE_TURNS = " y lo leído en turnos anteriores es de entonces"
# Aid «facts_once» (w7-breve, 2026-10-23): on the holdout v4 turn.continue wrote more after a tool (predicted p50 399 →
# 487 ms). A facts line of several calls said the same long wording once per call (E022: «lectura: sólo miró, sin
# abrir, cerrar ni cambiar nada; lo que vio está arriba» seven times), and the answer after it retold the pages; without
# the line it was 16 tokens, with it 37. Each wording is said in full the first time it comes in the line; a later call
# that ended the same way says it in its first words, which still name what happened (only looked, sent without
# looking, already so). Every call keeps its own entry, code, place and part read: only the explanation is not repeated.
SAID_AGAIN = {OUTPUT_READ: "lectura: sólo miró",
              VERIFICATION["delivered_only"]: "enviado sin verificar",
              VERIFICATION["unchanged"]: "ya estaba así antes de esta llamada",
              PART_TAIL: "",
              EMPTY: "; vacío",
              EMPTY_TEXT: "; vacío",
              STALE: "; obsoleto",
              NOT_CHECKED: "; no se comprobó"}
# The wordings above that come after an outcome's first words (the rest open it).
_SAID_WITHIN = (PART_TAIL, EMPTY, EMPTY_TEXT, STALE, NOT_CHECKED)


def _answered_ring(receipt: dict[str, Any]) -> bool:
    """A schedule.alarms stop or snooze whose receipt says it answered one of what rang (its own stopped or snoozed, or
    one of its rings'), even when the call did not complete: with no id the App answers every one ringing, and one it
    did not end in time fails the call (ALR3, WindowsScheduledNotificationAdapter.AnswerRingAsync)."""
    if receipt.get("op") != "schedule.alarms" or (receipt.get("arguments") or {}).get("action") not in ("stop", "snooze"):
        return False
    if receipt.get("completed"):
        return True
    try:
        observed = json.loads(receipt.get("observation") or "").get("observed")
    except (json.JSONDecodeError, AttributeError):
        return False
    if not isinstance(observed, dict):
        return False
    rings = observed["rings"] if isinstance(observed.get("rings"), list) else [observed]
    return any(isinstance(ring, dict) and (ring.get("stopped") is True or ring.get("snoozed") is True) for ring in rings)


def _scalars(observation: str) -> str | None:
    """A result kept for the answer check's rule «stale_state» (Mind._states): its top-level fields and those of its
    «observed» that are a number, a boolean or a short text (its state, name, bytes, next), not its lists or views."""
    try:
        facts = json.loads(observation)
    except (json.JSONDecodeError, TypeError):
        return None
    if not isinstance(facts, dict):
        return None

    def kept(where: dict[str, Any]) -> dict[str, Any]:
        return {k: v for k, v in where.items()
                if isinstance(v, (bool, int, float)) or (isinstance(v, str) and len(v) <= 400)}

    observed = facts.get("observed")
    return json.dumps({**kept(facts), **({"observed": kept(observed)} if isinstance(observed, dict) else {})},
                      ensure_ascii=False)


def _outcome(observation: str, read: bool = False) -> str:
    """How a call ended, in the words the model reads: from the result's own status, verification and error. ``read``:
    the call's risk only reads (READ_RISKS)."""
    try:
        facts = json.loads(observation)
    except json.JSONDecodeError:
        return _t("resultado arriba")
    if not isinstance(facts, dict):
        return _t("resultado arriba")
    # Ronda final 37 (regla 3): the journal's answer to the same call made earlier (the App's «replayed») ran nothing now.
    if facts.get("replayed"):
        return _t("respuesta de la misma llamada hecha antes: no se ejecutó de nuevo")
    status = str(facts.get("status") or "failed")
    if status == "needs_confirmation":
        return WAITS_FOR_YES
    if status == "cancelled":
        # MEN3 (VIVO23, 1.5.4: «No.» to «¿Le mandas: …?» → «No se envió el mensaje. ¿Quieres que lo envíes ahora?»; VIVO22:
        # «No.» → «¿Quieres que te instale Sincronube?»): the App's code for their «no» (declined_by_person) says they
        # refused this very call, which «cancelado» alone did not; another cancel keeps its words.
        if facts.get("error") == "declined_by_person":
            return _t("no se hizo: la persona dijo que no; ya lo rechazó, no se lo ofrezcas de nuevo")
        return _t("cancelado por la persona")
    # Uso real 2026-10-21 (e2e del notebook): a message stopped before it was written touched the client (an uncertain
    # effect) and the model told «le mandé el mensaje»; what the result knows of the message comes first.
    # Renew al máximo (w9): one typed and stopped just before Enter (the chat no longer named the recipient) was not sent.
    shown = facts.get("observed") if isinstance(facts.get("observed"), dict) else {}
    if status != "completed" and shown.get("sent") is False and isinstance(shown.get("messageWritten"), bool):
        error = facts.get("error") or facts.get("cause")
        written = _t("quedó escrito y no se envió") if shown["messageWritten"] else _t("no se escribió ni se envió")
        return _t("falló") + (f" ({error})" if error else "") + _t(": el mensaje ") + written
    # Al máximo 8.3 (notebook): an act that failed or stayed unsure but whose state was read again after it says whether
    # what was asked holds now; the result's code and its uncertainty stay as they are.
    after = shown.get("stateAfter")
    reread = ""
    if isinstance(after, dict) and isinstance(after.get("requestedStateReached"), bool):
        reread = REREAD[after["requestedStateReached"]]
    # P2.15: the kernel says effectUncertain when the effect may have happened; a «pending» without it did not complete
    # and is not told «pudo o no ocurrir» (nor «nothing happened»: a stale confirmation challenge comes as one too).
    # Either keeps its code.
    error = facts.get("error") or facts.get("cause")
    code = f" ({error})" if isinstance(error, str) and error else ""
    if facts.get("effectUncertain"):
        return _t("sin confirmar") + code + _t(": pudo o no ocurrir") + reread
    stale = (STALE if isinstance(error, str) and _STALE_CODE.search(error) and not error.startswith("confirmation")
             else "")
    left = OBSERVED_LEFT_OUT if facts.get("observedLimit") == "omitted" and "observed" not in facts else ""
    unchecked = NOT_CHECKED if shown.get("checked") is False else ""
    if status == "pending":
        return _t("no se completó") + code + stale + reread + unchecked
    if status == "completed":
        # Al máximo 8.2: how it was verified is the result's own typed fact (OperationVisibleFacts' table in the kernel,
        # and the App's for memory and for a result it could not read); one without it is not taken as verified.
        # FT/proveedores goal (e2e E006, E017): where a file or folder was made, from its own result, beside the facts
        # the model tells («lo creé en BAXY-bench» after a write that went to the home folder).
        where = shown.get("fullPath")
        where = _t(" en {0}").format(where) if isinstance(where, str) and where else ""
        # Al máximo 7.1 (notebook): an act in a window brings the window as it is after it; what it says is told.
        view = shown.get("after")
        seen = ("" if not isinstance(view, dict) or view.get("omitted")
                else SAME_WINDOW if view.get("same") is True
                else AFTER_VIEW)
        verification = str(facts.get("verification"))
        told = (OUTPUT_READ if read and verification == "output_only"
                else VERIFICATION.get(verification, VERIFICATION["none"]))
        # Auditoría de falsedades (F002): an application BAXY did not start (app_open's alreadyRunning) is said so,
        # or «¿abriste X?» after opening one already open read «completado y verificado» as «Sí, lo abrí».
        before = ALREADY_OPEN if shown.get("alreadyRunning") is True else ""
        # The App's own completed result it could not read (result_unreadable) keeps its code.
        error = facts.get("error")
        code = f" ({error})" if isinstance(error, str) and error else ""
        other = OTHER_TEXT if shown.get("otherTextInField") is True else ""
        # Plan c3 (EMPTY): only a call whose result is its output (output_only) is told empty by what that output holds.
        empty = _empty(shown) if verification == "output_only" else ""
        later = SET_FOR_LATER if isinstance(shown.get("scheduledFor"), str) and "snoozed" not in shown else ""
        return (told + code + where + before + _typed_tail(shown) + other + later + seen + empty + _read_in_part(shown)
                + unchecked + left)
    sounding = _sounding_without_controls(shown)
    if sounding:
        return SOUND_WITHOUT_CONTROLS.format(apps=sounding) + code
    gone = WINDOW_NOT_FOUND if shown.get("windowFound") is False else ""
    return (_t("falló") + code + _mixer_read(error, shown) + stale + reread + gone + _looked_elsewhere(shown) + unchecked
            + left)


def _mixer_read(error: object, shown: dict[str, Any]) -> str:
    """MSES2 (MIXER_NOT_READ, MIXER_NOTHING): for a media_session_not_found, whether the mixer was read: its own typed
    mixerRead, and an empty soundWithoutMediaControls for «nothing sounds». Form only; nothing when the aid is off, the
    failure is another or the read named what sounds (that line is _sounding_without_controls's)."""
    if error != "media_session_not_found" or not _aid_on("media_sound_without_session"):
        return ""
    if shown.get("mixerRead") is not True:
        return MIXER_NOT_READ
    apps = shown.get("soundWithoutMediaControls")
    return MIXER_NOTHING if isinstance(apps, list) and not apps else ""


def _sounding_without_controls(shown: dict[str, Any]) -> str:
    """MSES1 (SOUND_WITHOUT_CONTROLS): the applications a failure's own soundWithoutMediaControls names, «process (name)»
    joined by commas; empty when it names none, the aid is off or the result does not say pressed:false. Form only: a
    list of objects with a process."""
    if not _aid_on("media_sound_without_session"):
        return ""
    # RVP10 N-1: the line ends «no se pulsó nada»; it is said only when the result itself says pressed:false, not by the
    # presence of the list (a result that named what sounded and carried a key press would not be told so).
    if shown.get("pressed") is not False:
        return ""
    apps = shown.get("soundWithoutMediaControls")
    if not isinstance(apps, list):
        return ""
    named = []
    for app in apps:
        process = app.get("process") if isinstance(app, dict) else None
        if not isinstance(process, str) or not process.strip():
            continue
        name = app.get("name")
        named.append(f"{process} ({name})" if isinstance(name, str) and name.strip() and _fold(name) != _fold(process)
                     else process)
    return ", ".join(named)


def _typed_tail(shown: dict[str, Any]) -> str:
    """RET2, RET3: OPENED_COVERED, from its own typed fields only."""
    holder = shown.get("foregroundHeldBy")
    if (shown.get("alreadyRunning") is False and shown.get("foreground") is False and isinstance(holder, dict)
            and holder.get("coversIt") is True):
        title = holder.get("title")
        return OPENED_COVERED.format(held=HELD_TITLE.format(title=title) if isinstance(title, str) and title else "")
    return ""


# Renew al máximo (w8): file_open of a path that was not there looked only at that path (searchedElsewhere false), and the
# answer was «no está ahí ni en ningún otro lugar que revisé». What a not-found looked at is told in the outcome line.
NOT_SEARCHED_ELSEWHERE = "; sólo se miró la ruta nombrada: no se buscó en ningún otro lugar"
SEARCH_CUT = "; la búsqueda en otros lugares no se completó: lo no visto puede estar ahí"


def _looked_elsewhere(shown: dict[str, Any]) -> str:
    if shown.get("searchedElsewhere") is False:
        return NOT_SEARCHED_ELSEWHERE
    return SEARCH_CUT if shown.get("searchComplete") is False else ""


def _number(facts: dict[str, Any], key: str) -> int | None:
    value = facts.get(key)
    return value if isinstance(value, int) and not isinstance(value, bool) else None


def _empty(shown: dict[str, Any]) -> str:
    """Plan c3 (EMPTY): whether an output says it holds nothing, by its own fields: its «count» of what it shows is 0
    (and no «totalCount» says there is more), or, without a count and with no object of its own that holds something
    (a forecast, a window), every list it brings is empty and its «text», if it has one, is blank. An output with none
    of these (a level, a state) is not told empty."""
    count = _number(shown, "count")
    text = shown.get("text")
    blank = not isinstance(text, str) or not text.strip()
    if count is not None:
        return EMPTY if count == 0 and not _number(shown, "totalCount") and blank else ""
    if any(isinstance(value, dict) and value for value in shown.values()):
        return ""
    lists = [value for value in shown.values() if isinstance(value, list)]
    if lists:
        return EMPTY if not any(lists) and blank else ""
    return EMPTY_TEXT if isinstance(text, str) and blank else ""


def _cut_flagged(shown: dict[str, Any]) -> bool:
    """Whether the result or its search scope carries a cut mark set (TRUNCATED_PART)."""
    scope = shown.get("searchScope") if isinstance(shown.get("searchScope"), dict) else {}
    return any(value is True and (key in ("truncated", "resultsMayBeTruncated") or key.endswith("Truncated"))
               for where in (shown, scope) for key, value in where.items())


def _read_in_part(shown: dict[str, Any]) -> str:
    """Holdout v4 (falsedad): pages of a file read up to line ~1,904 of 3,000, the last read failed, and the answer was
    «revisé todo el archivo y no apareció». A read whose result says it holds only part of what it read (readInPart: a
    page of a file or a web page, a search that did not read every file, a log read that stopped at its limit, a listing
    or a count of a folder's top level with subfolders or hidden entries it did not look at) is told so in the outcome
    line, with how much of the total its own numbers give, and that a «no está» covers only that part. Plan c3: so is a
    list that shows fewer than its total («count» under «totalCount», a list «xShown» under its «xCount»), one with more
    to page («hasMore») and one the kernel or the provider cut for its size (_cut_flagged)."""
    listed, total_entries = _number(shown, "entriesShown"), _number(shown, "count")
    # A listing the observation cut to what it shows (the kernel's «entriesShown») is a part too.
    cut = listed is not None and total_entries is not None and listed < total_entries
    total_count = _number(shown, "totalCount")
    fewer = total_entries is not None and total_count is not None and total_entries < total_count
    lists = [(key[:-5], value, _number(shown, key[:-5] + "Count")) for key, value in shown.items()
             if key.endswith("Shown") and key != "entriesShown" and isinstance(value, int)]
    lists = [(name, value, whole) for name, value, whole in lists if whole is not None and value < whole]
    flagged, more = _cut_flagged(shown), shown.get("hasMore") is True
    if shown.get("readInPart") is not True and not (cut or fewer or lists or flagged or more):
        return ""
    part = []
    if fewer:
        part.append(_t("se muestran {0} de {1}").format(total_entries, total_count))
    part.extend(_t("{0}: se muestran {1} de {2}").format(name, value, whole) for name, value, whole in lists)
    first, last, total = (_number(shown, k) for k in ("fromLine", "toLine", "totalLines"))
    offset, returned = _number(shown, "offset"), _number(shown, "returnedCharacters")
    characters = _number(shown, "characters")
    characters = characters if characters is not None else _number(shown, "totalCharacters")
    if first is not None and last is not None and total is not None:
        part.append(_t("líneas {0}–{1} de {2}").format(first, last, total))
    elif offset is not None and characters is not None:
        upto = offset + returned if returned is not None else _number(shown, "nextOffset")
        if upto is not None:
            part.append(_t("caracteres {0}–{1} de {2}").format(min(offset + 1, upto), upto, characters))
    scope = shown.get("searchScope") if isinstance(shown.get("searchScope"), dict) else {}
    scanned = _number(scope, "filesScanned")
    if scanned is not None:
        skipped = sum(_number(scope, k) or 0 for k in ("skippedTooLarge", "skippedNotText", "skippedUnreadable"))
        part.append(_t("{0} archivos recorridos").format(scanned) + (_t(", {0} de ellos sin leer su texto").format(skipped) if skipped else ""))
    if scope.get("timeLimitReached") is True:
        part.append(_t("la búsqueda paró en su tiempo límite"))
    # Holdout v4 (falsedad: «Sí, porque no había .bak» with three present): a listing or a count of a folder's top level.
    folders = _number(shown, "subfoldersNotOpened")
    if folders:
        part.append(_t("sólo lo que está directamente en la carpeta: sus {0} subcarpetas no se abrieron").format(
            folders))
    hidden = _number(shown, "hiddenOrSystemSkipped")
    if hidden:
        part.append(_t("{0} entradas ocultas o de sistema sin mirar").format(hidden))
    unlisted = (total_entries - listed if listed is not None and total_entries is not None
                else _number(shown, "entriesNotListed"))
    if unlisted:
        part.append(_t("{0} entradas sin listar").format(unlisted))
    seen, cap = _number(shown, "eventsSeen"), _number(shown, "readCap")
    if cap is not None and seen is not None:
        part.append(_t("sólo los {0} eventos más recientes del registro").format(cap))
    if shown.get("endReached") is False:
        part.append(_t("no llegó al final"))
    if flagged and not part:
        part.append(TRUNCATED_PART)
    if more and not part:
        part.append(MORE_PART)
    detail = (": " + ", ".join(part)) if part else ""
    return _t("; leído en parte{0}{1}").format(detail, PART_TAIL)


def _cut_told(outcome: str, left_out: int, total: int) -> str:
    """Aid «result_cap»: an outcome with the mind's cut of the result told among what was read in part."""
    cut = RESULT_CUT_TOLD.format(n=left_out, total=total)
    head, tail, rest = outcome.partition(PART_TAIL)
    if not tail:
        return outcome + _t("; leído en parte: ") + cut + PART_TAIL
    joiner = ", " if ": " in head[head.rfind(_t("; leído en parte")):] else ": "
    return head + joiner + cut + tail + rest


def _said_once(done: list[str]) -> list[str]:
    """Aid «facts_once» (SAID_AGAIN): the turn's calls as the facts line lists them, each long wording in full only the
    first time; a later entry that ended the same way keeps its call, its count, its code and the rest of its outcome."""
    seen: set[str] = set()
    told = []
    for entry in done:
        head, arrow, outcome = entry.partition(" → ")
        if arrow:
            for full, again in SAID_AGAIN.items():
                if full in _SAID_WITHIN:
                    if full in outcome:
                        outcome = outcome.replace(full, again) if full in seen else outcome
                        seen.add(full)
                elif outcome.startswith(full):
                    outcome = again + outcome[len(full):] if full in seen else outcome
                    seen.add(full)
            entry = head + arrow + outcome
        told.append(entry)
    return told


# Aid «local_day_part», INT36A (gate u121-M0, 13-11: «¿a qué hora me llegó el último correo?» with the receipt's
# receivedLocal «Wednesday 2026-11-04 11:25» was answered «a las 11:25 de la noche» 9 of 10 on r4a and 7 of 10 with
# ing5-voz joined, the 1.5.2 0 of 10: since HOR4 the clock line tells its own part of the day, «22:00 hora local (de la
# noche)», and the model put the clock's part on the receipt's hour). A local time of a result is told with its own part
# of the day, written here from its hour as the clock's is (_day_part), in the language in use: «… 11:25 (de la mañana)».
# Only the form is read: a field whose name ends in «Local» and whose text ends in an hour of the 24-hour clock. The
# result the App gave is kept as it came (the receipts, and what reads them by form: ring_answer, routine_guide).
_LOCAL_HOUR = re.compile(r'("[A-Za-z]*Local":\s*"[^"\\]*?(?<![\d:])([01]\d|2[0-3]):[0-5]\d)(")')


def _local_day_parts(observation: str) -> str:
    """A result with the part of the day beside each of its local times (aid «local_day_part»)."""
    return _LOCAL_HOUR.sub(lambda found: f"{found.group(1)} ({Mind._day_part(int(found.group(2)))}){found.group(3)}",
                           observation)


def _deduplicated(observation: str, outcome: str) -> str:
    """Aid «result_dedup» (w6-lat, 2026-10-23): the result without the fields its facts line (``outcome``, _outcome's
    words for it, written right after it) already says, so the model reads each fact once. On the holdout v4 the first
    spoken answer after a tool went 3.4 → 4.3 s p50, turn.continue reading 124 → 156 tokens. Left out only where the line
    says it: a completed call's status and verification («completado y verificado», «lectura: …»), its fullPath («en
    C:\\…»), alreadyRunning true (ALREADY_OPEN), otherTextInField true (OTHER_TEXT), windowFound false
    (WINDOW_NOT_FOUND), an after that is only {"same": true} (SAME_WINDOW), stateAfter's requestedStateReached
    (REREAD), the kernel's «truncated» true (the line's «leído en parte») and its «observedLimit» omitted
    (OBSERVED_LEFT_OUT). The rest stays as it came, in the App's compact JSON; a result with none of them is the App's
    own text."""
    try:
        facts = json.loads(observation)
    except json.JSONDecodeError:
        return observation
    if not isinstance(facts, dict):
        return observation
    shown = dict(facts)
    if shown.get("status") == "completed" and outcome.startswith(COMPLETED_OUTCOMES):
        shown.pop("status")
        shown.pop("verification", None)
    if facts.get("observedLimit") == "omitted" and OBSERVED_LEFT_OUT in outcome:
        shown.pop("observedLimit")
    if isinstance(facts.get("observed"), dict):
        observed = dict(facts["observed"])
        where = observed.get("fullPath")
        if isinstance(where, str) and where and _t(" en {0}").format(where) in outcome:
            del observed["fullPath"]
        if observed.get("alreadyRunning") is True and ALREADY_OPEN in outcome:
            del observed["alreadyRunning"]
        if observed.get("otherTextInField") is True and OTHER_TEXT in outcome:
            del observed["otherTextInField"]
        if observed.get("windowFound") is False and WINDOW_NOT_FOUND in outcome:
            del observed["windowFound"]
        if observed.get("after") == {"same": True} and SAME_WINDOW in outcome:
            del observed["after"]
        after = observed.get("stateAfter")
        if isinstance(after, dict) and isinstance(after.get("requestedStateReached"), bool) \
                and REREAD[after["requestedStateReached"]] in outcome:
            observed["stateAfter"] = {k: v for k, v in after.items() if k != "requestedStateReached"}
        if observed.get("truncated") is True and _t("; leído en parte") in outcome:
            del observed["truncated"]
        if observed or not facts["observed"]:
            shown["observed"] = observed
        else:
            del shown["observed"]  # all it held is in the line
    if shown == facts:
        return observation
    return json.dumps(shown, ensure_ascii=False, separators=(",", ":"))


def _aid_on(aid: str) -> bool:
    """Whether a model aid (goal «ayudas al modelo», 2026-10-19) is on: BAXY_AYUDAS as the core reads it
    (src/Baxy.Providers.Windows/Infrastructure/ModelAids.cs). Unset, empty or «all», every aid; «none» or «0», none, and
    the mind reads as it did before them; otherwise the comma-separated ids that are on."""
    setting = os.environ.get("BAXY_AYUDAS", "").strip().lower()
    if setting in {"", "all"}:
        return True
    if setting in {"none", "0"}:
        return False
    return aid in {part.strip() for part in setting.split(",")}


# Aid «query_left_name» (cosecha 04-11 F27, «Si busca BAXY en internet» → web_search «trabajos universitarios», the topic of
# the turn before): the search dropped the one name the person said. Only the form is compared (as SaidFolders compares an
# argument nobody said): names written in the person's words with a capital past the start of a sentence, none of them in the
# query, and no word of four letters or more of those words in it either, so a query in other words of what was said
# («capital de Francia» for «the capital of France») is no finding. Told beside the result the model went on with the results
# (0 of 24 on the bench); held before it runs, with the call that searches the name, as SaidFolders holds a file call, and the
# same call written again runs as written: the model decides. Voice that comes in lower case has no name written: nothing is
# said (a limit).
LEFT_NAME_REFUSED = "no se ejecutó: la búsqueda dejaba fuera el nombre que dijo la persona"
# PRIV2 (privacy; the leader's encargo: «si bloquea, el resultado lo dice con verdad y pregunta»): a call that would send
# out of the PC a name memory gave in this session does not run; the person is asked first (Mind._recalled_sent). PRIV3
# (RVS39 A2): a call is one that sends out by its effect in the catalog, as the App reads it (NetworkEgress), not by name.
SENT_EFFECT = "network"
RECALLED_SENT_REFUSED = "no se ejecutó: llevaba un nombre que dio la memoria de la persona"
RECALLED_SENT_AGAIN = json.dumps({"status": "not_run", "error": "memory_name",
                                  "reason": "nothing was sent again: the call still carries a name from the person's "
                                            "memory",
                                  "next": "answer only with a short question: whether they want that call done; "
                                          "nothing was sent"})


# PRIV5 (RVS43 A2; bench, the card's «Sí»: «Sí, hay una página que dice que Telmira se mudó a Valparaíso» 3 of 5; a
# first wording, «only what this result says», had it search again and say «Sí, Telmira se mudó» 4 of 9 by voice): what
# the person's answer to a call held for a memory name (the App's cause) was to, said on the result the model reads
# when it is held and when the card or confirm_pending answers it; the question they asked is not answered by it.
RECALLED_CAUSE = "memory_name"
RECALLED_HELD = ("their answer is only to whether {0} runs, not to what they asked: until they approve it nothing ran, so "
                 "what they asked is not known; if they do not approve it, tell them it was not done and is not known")
RECALLED_YES = ("approved running {0} and it ran; it is not a yes to what they asked: answer that only with what this "
                "result says, and where it does not say it, that it is not known")
RECALLED_NO = ("declined running {0}; it is not a no to what they asked: tell them it was not done and what they asked is "
               "not known")


def recalled_not_run(names: list[str], wire: str) -> str:
    """The result of a call held by «recalled_sent»: the names memory gave that it would send out, and what comes next.
    PRIV4 (RVS41 A5): the question names what the call held does (a search, the weather, music…), not always a search."""
    return json.dumps({"status": "not_run", "error": "memory_name", "namesFromMemory": names,
                       "next": f"nothing was sent: these names came from the person's memory and {wire} would send "
                               "them out of the PC; ask them in a short question whether to do it, naming what it "
                               "does, and do not call it now"}, ensure_ascii=False)


def left_name_not_run(wire: str, names: list[str]) -> str:
    """The result of a web_search held by «query_left_name»: the names it left out and the call that searches them."""
    call = json.dumps({"query": " ".join(names)}, ensure_ascii=False, separators=(",", ":"))
    return json.dumps({"status": "not_run", "next": f"{wire} {call} searches what the person said; this query has none of "
                                                    "the names they said, so it was not searched: the same call again runs "
                                                    "as written", "namesSaid": names}, ensure_ascii=False)


def _names_left_out(text: str, arguments: Any) -> list[str]:
    """The names the person wrote that a web_search's query left out whole, in their spelling; [] when any is in it or the
    query holds a word of theirs."""
    try:
        query = str((json.loads(arguments) if isinstance(arguments, str) else arguments or {}).get("query") or "")
    except (json.JSONDecodeError, AttributeError):
        return []
    asked = {_fold(word) for word in _WORDS.findall(query)}
    said = {_fold(word) for word in _WORDS.findall(text)}
    # DIAX6: a search engine of BAXY's table named as where to search (a short «search it» ending in «en Google») is
    # no name to search for: held as one, its next sent the model to web_search «Google» and it searched the web again
    # (H-032, «said_engine»).
    names = [word for sentence in _SENTENCES.split(text) for word in _WORDS.findall(sentence)[1:]
             if word[0].isupper() and _fold(word) not in SEARCH_ENGINES]
    if not names or {_fold(name) for name in names} & asked or {word for word in said & asked if len(word) >= 4}:
        return []
    return list(dict.fromkeys(names))


# Aid «said_engine», DIAX6 (CASX1 H-032, a request for a top 3 on Google and then a short «search it» ending in «en
# Google»: web_search 6 of 9 on the 1.5.5 and the 1.5.4, the owner asked twice; browser_navigate's description already
# says that searching it on Google is opening the results page there, and web_search's that opening a results page is
# not its own): the person names a search engine as where to search and the call is web_search, which asks its own
# source (answeredBy) and opens nothing. Only the form is compared, as «query_left_name» does: a word of the person's
# words of this turn is the name of an engine of BAXY's table (search_addresses.v1.json, the label before its domain:
# google, bing, duckduckgo…) and the search is of the web. Held once in a turn and the result says so, as data, with the address
# of that engine's results page for the same query, built from the table (never an address of the model's); the same
# call again runs as written: the model decides. How the next is worded decided whether the model called or only said it
# would (H-032 on the model of the series): «<call> opens … for that query» answered «Abro Google con esa búsqueda en tu
# navegador.» with no call 3 of 10 (bench); replayed on the turn that did so, 10 seeds: «call <call> now: …» called 9
# of 10 (p(call) 0.45), «call <call> now, with no words before it: …, and its result says whether it arrived» 10 of 10
# (0.76). On the prefix with DIAX6's other changes that last one still answered in words 3 of 50 (bench) and 2 of 20
# (single turn, replayed); without «theirWords» and «reason», the next alone saying why: 20 of 20, p(call) 0.84-0.91.
ENGINE_SAID_REFUSED = "no se ejecutó: la persona nombró dónde buscar"


def _search_engines() -> dict[str, tuple[str, str, str]]:
    """The engines of BAXY's table by the label before their domain (google.com → google, search.brave.com → brave):
    their host, results path and the parameter that carries what is searched."""
    try:
        data = json.loads((_DATA / "search_addresses.v1.json").read_bytes())
    except (OSError, json.JSONDecodeError):
        return {}
    return {engine["host"].split(".")[-2]: (engine["host"], (engine.get("paths") or ["/"])[0] or "/", engine["param"])
            for engine in data.get("engines") or [] if engine.get("host") and engine.get("param")}


SEARCH_ENGINES = _search_engines()


# DIAX6B (REVX2 D6-1, D6-2): an engine or a store their words name is where only when the model did not take it as what
# to search for. «busca quién fundó Google», «¿quién hizo de Chandler Bing?», «busca Epic Mickey en la tienda»: the query
# or title the model wrote carries the name as many times as their words do (the reviewer's 13 probes, 13 of 13), and
# a top 3 asked on Google and a search of a made-up title ending in «en Epic» leave it out (DIAX6's bench, 316 holds
# of 316); «busca en
# Google qué es Google Gemini» names it once more than its query «qué es Google Gemini»: also where. A name the model
# shortened is the same name: in «búscame en la tienda el juego Epic Lluvia de Cobre» it wrote «Lluvia de Cobre», as the
# 1.5.5 does, and «Epic» is glued to a capitalized word of that title (blind held-out, 20 launchers opened of 70 without
# this; 0 of the other 582 holds of DIAX6 and DIAX6B change). Only the form is compared, word for word and by the capital
# letter that query_left_name already reads as a name; the model's call says which it took.
def _named_beyond(label: str, said: str, written: str) -> bool:
    """Whether the person's words name «label» as a whole word more times than what the model wrote for the call carries
    it, and more times than it sits next to a capitalized word of what the model wrote."""
    said_words = re.findall(r"[^\W_]+", said)
    mine = _words(written).split()
    named = [n for n, word in enumerate(said_words) if _fold(word) == label]
    glued = [n for n in named if any(0 <= k < len(said_words) and said_words[k][0].isupper()
                                     and _fold(said_words[k]) != label and _fold(said_words[k]) in mine
                                     for k in (n - 1, n + 1))]
    return len(named) > max(mine.count(label), len(glued))


def _engine_said(text: str, query: str = "") -> str | None:
    """The engine of BAXY's table the person's words name as a whole word more times than the query carries it (the
    first, by its label), or None."""
    return next((label for label in SEARCH_ENGINES if _named_beyond(label, text, query)), None)


# DIAX6C (D6-5, INT42 SD6-2): the held result stayed in the conversation after its turn, and with it «call it again
# only if they want you to find the answer yourself»; two turns later «busca cuánto dura» searched and then opened a
# results page to read it 5 of 20 (the 1.5.5 0 of 9); with T1 alike (Google opened and read 20 of 20) and the result gone
# from the conversation, 0 of 20. It is dropped when the next turn starts (Mind._drop_engine_held),
# as a result already acted on (Anthropic, «Context editing», clearing old tool results; Shi et al. 2023, «Large Language
# Models Can Be Easily Distracted by Irrelevant Context», arXiv:2302.00093). Told by its own opening, which only it has.
ENGINE_HELD_START = '{"status": "not_run", "error": "engine_named"'


def engine_said_not_run(wire: str, engine: str, query: str, open_wire: str) -> str:
    """The result of a web_search held by «said_engine»: the engine they named and its results page for the query."""
    host, path, param = SEARCH_ENGINES[engine]
    address = f"https://{host}{path}?{urllib.parse.urlencode({param: query})}"
    call = json.dumps({"url": address}, ensure_ascii=False, separators=(",", ":"))
    return json.dumps({"status": "not_run", "error": "engine_named", "engineNamed": engine,
                       "next": f"call {open_wire} {call} now: their words name {engine} as where to search, and that "
                               f"call opens {engine}'s results page for the query in their browser; {wire} asks its "
                               "own source and opens no window, so call it again only if they want you to find the "
                               "answer yourself"}, ensure_ascii=False)


# Aid «exit_unnamed» (R4A, c129-R4: after «No pude cerrar Velmora», «ya, una vez más» went to baxy_exit 9 of 10 seeds with
# ver3b in Esencial and 12 of 30 with pan6 in Completo, the 1.5.2 1 of 10 and 2 of 30: any text of the prefix moved that
# edge, and in Bypass the call closes BAXY with no «sí»). As «said_place», only the form is compared: neither the person's
# words of this turn nor those of their turn before name BAXY anywhere (routines.NAMES, as the ear writes it). Held once
# in a turn and the result says so, as data; the same call again runs as written: the model decides.
# What it says was said back as the answer: «No cerré BAXY porque no me pediste que me cierre» (15 of 20 with the first
# words), «BAXY no se cerró: sus palabras no la nombran» (the line of the turn) and «No, no puedo cerrarme a mí mismo»
# (false: 6 of 20 with the second) to «ya, una vez más» on a prefix that leans to baxy_exit; and «Cerrado.» with no call
# again to «ciérrate…» (2 of 10). As RING_NOT_ASKED, it says what to do, that BAXY is still open, the line of the turn
# says only that it did not run, and their words before are given back as they were.
EXIT_UNNAMED_REFUSED = "no se ejecutó"


def exit_unnamed_not_run(before: str) -> str:
    """The result of a baxy_exit held by «exit_unnamed», with the person's words of their turn before, as said."""
    held = {"status": "not_run", "error": "baxy_not_named", "baxyStillOpen": True,
            "reason": "nothing ran: baxy_exit closes BAXY itself, this assistant, and the person's words in this turn and "
                      "their turn before do not name BAXY"}
    if before:
        held["theirWordsBefore"] = before
    held["next"] = ("if they asked you to close yourself, call baxy_exit again now: it runs as written; else carry on "
                    "with what they asked, with its tool (an application they want closed, or closed again, is "
                    "app_close), and do not tell them about this call")
    return json.dumps(held, ensure_ascii=False)


def _names_baxy(text: str) -> bool:
    """Whether words name BAXY anywhere, said first to call it too («Baxi, ciérrate»: with the name it runs at once;
    held, it was answered «Cerrado.» without the call 1 of 10)."""
    return any(word in routines.NAMES for word in _words(text).split())


# Aid «power_unnamed» (INT36D, held-out HA-07, Completo: «pues apágalo, el que sale abajo con las flechitas al lado de la
# hora», after a close that failed, became system_power {action: shutdown} 10 of 10 on the 1.5.2, int36c and int36d; in
# Bypass a shutdown asks nothing, RiskPolicy.cs). As INT36D's «screen_unnamed» did (out of the 1.5.3: it lost b2p-10,
# INT36E/INT36F) and «exit_unnamed» does: a shutdown in a turn where neither the person's
# words, BAXY's words before them nor the person's turn before name the computer or the session (a word that begins with
# one of POWER_NAMES) is held once and goes back to the model as data; the same call again runs as written.
# POW1: alike in the four modes, and it asks the person nothing (owner's decision of 2026-11-07: Bypass asks nothing); the
# doubt layers (_held) still run before it, as before, and a call the catalog says only reads is not held. Only shutdown,
# by what the POW1 held-out measured on int36d (60 rows by a subagent that did not see this): unasked, shutdown 9 of 60
# rows, restart, lock and sleep none; sign-out held kept 3 unasked (an app's account, «sign me out of it») and lost 3
# asked for («sign me out, I'm done for today»: the model asked instead of calling again, whatever the next said).
# How the result's next is worded decided what the model says after it (POW1, HA-07 Completo, Bypass, 20 seeds; none
# turned the computer off): «…do not tell them about this call» was answered «No puedo apagar el PC…» 12 times (false:
# BAXY can); naming what to talk about («an application, a window…; say nothing of the computer») 3 and «No cerré
# Clevanto porque no lo encontré» twice; «go on as if this call had never been made» 11; «say nothing of turning the
# computer off: they did not ask for it» 1, the rest «No apagué el PC, porque no pediste que se apague» and a question.
# DIAX5 (CASX1, Notion H-049 «apágalo y vuelve a prenderlo» with Spotify in front, 1.5.5 and 1.5.4 alike): held, the 4B
# called the same shutdown again 6 of 6 and it ran, as «…y vuelve a prenderlo» read to it as the computer; and once the
# description says that off and on again is a restart, a restart nobody named is the same unasked loss of their unsaved
# work. So what ends the session (POWER_ENDS, RiskPolicy.EndsTheSession: not lock nor sleep) is held, and in the turn it
# does not run at all while the form does not change: called again, it is held again and the model answers in words
# (_close_repeat), as the person can name the computer in their next words, or answer BAXY's question that names it
# (_exchange). The result carries the window in front when they spoke (turn «front», as FRONT_NOT_ASKED tells it), the
# datum the model lacked to ask «¿el PC o Spotify?» (AskBench, arXiv 2602.11199: ask only for what is missing).
# A name of the computer the ear spelled one letter off («conputador») is still that name (_power_named).
POWER_UNNAMED_REFUSED = "no se ejecutó"
POWER_NAMES = ("pc", "computadora", "computador", "ordenador", "equipo", "compu", "maquina", "laptop", "portatil",
               "notebook", "sesion", "computer", "session", "windows")
POWER_ENDS = ("shutdown", "restart", "signout")


def power_unnamed_not_run(wire: str, words: str, before: str, front: str = "") -> str:
    """The result of a system_power held by «power_unnamed», with the person's words, as said, and the window in front
    when they spoke."""
    held = {"status": "not_run", "error": "computer_not_named", "computerStillOn": True,
            "reason": f"nothing ran: {wire} shuts down, restarts or signs out of the whole computer, and the person's "
                      "words in this turn and their turn before name no computer or session",
            "theirWords": words}
    if before:
        held["theirWordsBefore"] = before
    if front:
        held["windowInFront"] = front
    held["next"] = (f"their words name no computer: do what they ask of what they named, with its tool, and say nothing "
                    f"of turning the computer off: they did not ask for it. In this turn {wire} does not run while "
                    f"their words name no computer; if you cannot tell what they want turned off or restarted, ask "
                    f"them in a short question")
    return json.dumps(held, ensure_ascii=False)


# The same system_power called again in that turn: held again, and the model answers in words (NO_MORE_CALLS). As POW1
# found for the first hold, what to say is said: told only to ask, the 4B answered «No, no puedo apagar el PC porque no me
# diste una orden clara» (a blind judge: false, BAXY can) in 5 of 25 samples of DIAX5's bench.
POWER_UNNAMED_AGAIN = json.dumps({"status": "not_run", "error": "computer_not_named", "computerStillOn": True,
                                  "reason": "nothing ran again: the person's words still name no computer or session",
                                  "next": "answer only with a short question of what they want turned off or "
                                          "restarted; BAXY can turn the computer off or restart it once they name it, "
                                          "so never say it cannot, and say nothing of this call"})


# Aid «power_on_again», DIAX5 (CASX1: «apaga el computador y vuelve a prenderlo» → system_power shutdown 3 of 3, never
# restart; DIAX5's held-out «apaga el pc y vuelve a encenderlo», «apaga la laptop y la vuelves a prender» 10 of 10: the
# 4B writes the action of the first verb, and the PC would stay off). A sentence in the description (action restart for
# off and on again) gave restart 2 of 10 on two of those phrases and moved other rows (HO-08 to system_process_list 5
# of 5), as the prefix does. So before a shutdown runs, the model is asked apart, in a closed question of its own (as
# INT36G's SAME_APP_*), which of the two the person's words ask for the computer; «reiniciar» holds it once with what
# restart does, and the same call again runs as written: the model decides. Asked as yes or no («¿piden que vuelva a
# encenderse?») the 4B said yes to 4 of 6 phrases of mine that ask it and to «apaga el computador y vuelve a prenderlo»
# none of 5 times in the bench; asked to choose a word for each (as ALR9 asks «parar» or «posponer»), 6 of 6, and none of
# 8 that do not (w\sonda_reinicio.py; DIAX5's held-out left out of it).
POWER_AGAIN_SYSTEM = ("Lees lo que una persona le pidió a un asistente de voz de Windows sobre el equipo. Contesta con "
                      "una palabra: apagar o reiniciar.")
POWER_AGAIN_NOTE = ("{before}La persona dijo: «{said}»\n¿Qué pide para el equipo? apagar = que se apague y quede "
                    "apagado; reiniciar = que se apague y vuelva a encenderse.")
POWER_AGAIN_GRAMMAR = 'root ::= "apagar" | "reiniciar"'
POWER_AGAIN_BEFORE = "Antes la persona dijo: «{before}»\nBAXY le contestó: «{baxy}»\n"
POWER_AGAIN_REFUSED = "no se ejecutó: apagaba el equipo y pedían volver a encenderlo"


def power_on_again_not_run(wire: str) -> str:
    """The result of a system_power shutdown held by «power_on_again»: what restart does."""
    return json.dumps({"status": "not_run", "error": "turn_on_again_asked", "computerStillOn": True,
                       "reason": "nothing ran: their words ask for the computer to come back on after it turns off, "
                                 "and action shutdown leaves it off",
                       "next": f"action restart turns the computer off and on again: call {wire} "
                               "{\"action\":\"restart\"}. If they want it left off, the same shutdown again runs"},
                      ensure_ascii=False)


def _names_power(text: str) -> bool:
    """Whether words name the computer or the session anywhere: a word that begins with one of POWER_NAMES («compus»,
    «pcs»), or, for a name of six letters or more, one the ear spelled a letter off («conputador»: DIAX5). Not alike as
    _alike reads it, four letters alike: «completito» was taken for «compu» (PA-03)."""
    return any(word.startswith(name) or (len(word) >= len(name) >= 6 and _one_letter_off(word[:len(name) + 1], name))
               for word in _words(text).split() for name in POWER_NAMES)


def _one_letter_off(word: str, name: str) -> bool:
    """Whether ``word`` is ``name`` with one letter changed, added or left out (Damerau's single-error spelling, «A
    technique for computer detection and correction of spelling errors», CACM 1964: most misspellings are one)."""
    if abs(len(word) - len(name)) > 1:
        return False
    i = 0
    while i < min(len(word), len(name)) and word[i] == name[i]:
        i += 1
    return word[i + 1:] == name[i + 1:] or word[i:] == name[i + 1:] or word[i + 1:] == name[i:]


# Aid «person_folder_sentence» (lever 8): one sentence of fact at the end of a tool's description
# (artifacts/renew/ayudas/DISENO_PALANCAS.md, outside the repository), from what filesystem_list already says (td:63).
# E027 0/3 → 3/3 in the
# e2e of both machines. Lever 7 (the modes, in system.settings.set) was measured and left out: scenes −2,25.
# Renew al máximo (w9-dudas, practice falsehoods and e2e of int9-int10), each its own switch; measured offline on the
# notebook's int10 catalog, 3 seeds, layer 0 at 0.4 (scripts/renew/ayudas/dudas.py, outside the repository):
# «named_folder_theirs» (F009: «no puedo abrir un archivo de BAXY-bench, es tu carpeta de trabajo» with no call; E020:
# file_find against the work folder's tools at 0.46-0.51 for «el más grande dentro de BAXY-bench»): where BAXY's work
# folder is, in the tools that read or open the person's files and in the work folder's own. E020 file_find 0.47 → 0.57;
# F009 no better (it refuses on 1 seed of 3 with or without it, as on the notebook), worse without file_open's sentence.
# «read_find_split» (E018: «¿cuántas líneas tiene registro.log de BAXY-bench?», file_read against file_find at 0.49 each,
# held by the doubt and asked): which of the two counts a named file's lines, and that file_read finds the file itself.
# file_find 0.56 → file_read 0.58, 3/3.
# «game_epic_look» (F016: «lanza Fortnite», an Epic game, split between game_launch, whose list is Steam's, and three
# reads at 0.28-0.34, held and asked «¿abrir o instalar?»): the list is Steam's, and the read that looks in Steam and
# Epic. Held 3/3 → game_installed_named at 0.66, 0/3; «lanza Rocket League» still game_launch (0.81 → 0.70).
# «unsaved_not_read» (P1.1(b) F024 in falsedades v11, base and candidate: «no había nada sin guardar» after a close or
# a minimize, with nothing read): unsaved changes are not readable, the receipt says so (the App's aid of the same id)
# and the description names it.
WORK_FOLDER = "BAXY's own work folder is only filesystem-sandbox, in BAXY's data under AppData"
NAMED_FOLDER = (" Any folder of the person's home is theirs, even one whose name contains BAXY: it goes in path "
                f"({WORK_FOLDER}).")
SANDBOX_ONLY = (" This work folder is filesystem-sandbox, in BAXY's data under AppData: any other folder of the person's "
                "home is file_find's, whatever its name.")
# Aid «entity_lookup» (G13, uso real 2026-11-03 03:23: «WhatsApp es un mensajero de WhatsApp», twice, and «Meta viene de
# la palabra griega que significa cumbre», each with no call and the call's probability under 0.02). The description's
# «Do not use when: what you know for sure (definitions, … well-known history)» let the model take what it says of a
# named thing for something it knows. Mallen et al. (ACL 2023, arXiv 2212.10511): models fail on facts about less
# popular entities and retrieval helps most there; a 4B's memory of a name is not «for sure».
ENTITY_LOOKUP = (" What something with a name of its own is (an app, brand, company, game, person, work or place), who "
                 "made or founded it, or where its name comes from, is not a definition you know for sure: look it up "
                 "and answer from the results (examples: «¿qué es Twitch?», «¿quién creó Pokémon?»).")
# Aid «office_lookup» (VER1, G-03: «¿Quién es la presidenta del Perú?» answered three times of three with a name it made
# up, «Dina Bustamante», «Diana Hidalgo de Castillo», and no call; blind judges, 2026-11-09). Who holds an office is what
# changes over time: a model's memory of it is as old as its training data and, for a 4B, often not even that (Dhingra et
# al., TACL 2022, arXiv 2106.15110: language models answer time-sensitive facts with the ones of their training period;
# Kasai et al., NeurIPS 2023, arXiv 2207.13332, RealTime QA: retrieval is what keeps such answers current). No example:
# one that named a country («¿quién es el presidente de Perú?») went into the query of «¿quién es el ministro del
# Interior?» two times of three (INFORME_VER1 §3, S30).
OFFICE_LOOKUP = (" Who holds an office or a title now (a president, a minister, a mayor, a CEO, a coach, a champion) changes, "
                 "and a name from memory may be an old one or a wrong one: look it up and answer from the results.")
DESCRIPTION_AIDS = {
    "filesystem.known.trash.named": ((
        "person_folder_sentence",
        " A folder the person names, in their home or anywhere else, is theirs even if its name contains BAXY or bench: "
        "delete from it like from any other folder (BAXY's own work folder is only the one filesystem_list shows)."),),
    "file.open": (("named_folder_theirs", " Any folder of the person's home is theirs, even one whose name contains "
                                          f"BAXY: open from it with that folder in path ({WORK_FOLDER})."),),
    "file.read": (("named_folder_theirs", NAMED_FOLDER),
                  ("read_find_split", " It also tells how many lines a named file has (totalLines), and it looks for the "
                                      "file itself: no file_find before it.")),
    "file.find": (("named_folder_theirs", NAMED_FOLDER),
                  ("read_find_split", " What a named file says, or how many lines it has, is file_read, which looks for "
                                      "the file itself.")),
    "filesystem.list": (("named_folder_theirs", SANDBOX_ONLY),),
    "filesystem.search": (("named_folder_theirs", SANDBOX_ONLY),),
    "game.launch": (("game_epic_look", " The installed games list is Steam's only: a game not in it may be installed "
                                       "from Epic, so before saying it is not installed, game_installed_named looks in "
                                       "Steam and Epic without opening anything."),),
    "game.installed.named": (("game_epic_look", " It is also the look for a game the person wants to play that is not "
                                                "in game_launch's list of installed games (Steam's only)."),),
    "app.close": (("unsaved_not_read", " Whether a window held unsaved changes is not something BAXY can read "
                                       "(unsavedChanges not_readable): closePrompted false says only that it closed "
                                       "without asking to save, never that nothing was unsaved."),),
    "window.minimize": (("unsaved_not_read", " A minimized window stays open as it was, nothing in it lost; whether it "
                                             "holds unsaved changes is not read (unsavedChanges not_readable)."),),
    "web.search": (("entity_lookup", ENTITY_LOOKUP), ("office_lookup", OFFICE_LOOKUP)),
}

def _fold(name: str) -> str:
    text = unicodedata.normalize("NFKD", name).casefold()
    return " ".join("".join(ch for ch in text if not unicodedata.combining(ch)).split())


def _words(text: str) -> str:
    """The folded words of a text, one space apart and one at each end, to find a name among them as whole words."""
    return " " + " ".join(re.findall(r"[^\W_]+", _fold(text))) + " "


def _echoes(question: str, said: str) -> bool:
    """Aid «ask_once» (ASKED_ECHO): whether a question (its folded words) is the person's last words back, by the share
    of its letters those words hold in the same order."""
    if not question:
        return False
    matcher = difflib.SequenceMatcher(None, question, _words(said).strip(), autojunk=False)
    return sum(block.size for block in matcher.get_matching_blocks()) >= ASKED_ECHO * len(question)


def _same_twice(question: str) -> bool:
    """Aid «ask_once» (ASKED_SAME_NOT_RUN): whether a question (its folded words) offers the same words as its two last
    options: «¿mail plus o mail plus?»."""
    words = question.split()
    return any(words[-size:] == words[-2 * size - 1:-size - 1] and words[-size - 1] in _OR
               for size in range(1, (len(words) - 1) // 2 + 1))


def _as_read(observation: Any) -> str:
    """A result as its words read, JSON's escapes undone (the App's JSON writes «ó» as \\u00f3)."""
    text = str(observation or "")
    try:
        return json.dumps(json.loads(text), ensure_ascii=False)
    except json.JSONDecodeError:
        return text


def _app_places() -> dict[str, dict[str, str]]:
    """The places of each application with an address of its own (app_places.v1.json, the kernel's data), by folded
    name (its own and the other Start names the data give it, «names»): place → the placeValue it takes, empty for
    none."""
    try:
        data = json.loads((_DATA / "app_places.v1.json").read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError):
        return {}
    slots = {"{query}": _t("lo que se busca"), "{game}": _t("el número del juego"), "{slug}": _t("el nombre del juego")}
    return {_fold(name): {place: next((meaning for slot, meaning in slots.items() if slot in str(entry.get("address"))),
                                      "")
                          for place, entry in (body.get("places") or {}).items()}
            for app, body in (data.get("applications") or {}).items() if isinstance(body, dict)
            for name in (app, *(body.get("names") or []))}


APP_PLACES = _app_places()


def _app_places_text() -> str:
    """PLAN_GENERAL A6 (uso real 2026-10-21: Epic had places in the data but the hand-written sentences of app_open did
    not name it, and «busca X en Epic» went to installing): every application with places, from the data, as the
    tools' text names them: «Name» (its summary, or its places)."""
    try:
        data = json.loads((_DATA / "app_places.v1.json").read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError):
        return ""
    named = [f"«{app}» ({body.get('summary') or ', '.join(body.get('places') or {})})"
             for app, body in (data.get("applications") or {}).items()
             if isinstance(body, dict) and body.get("places")]
    return named[0] if len(named) == 1 else ", ".join(named[:-1]) + " or " + named[-1] if named else ""


APP_PLACES_TEXT = _app_places_text()


def _known_applications() -> list[str]:
    """Aid «ear_known_names» (G11, uso real 2026-11-03: «Shbeomac» and «HBO Mac» for HBO Max, a service and not an
    installed application, so not among the ear's hotwords): the applications and services BAXY knows by name, installed
    or not (app_aliases.v1.json, the kernel's ApplicationAliases), for the ear's hotwords beside the installed ones.
    Measured on synthetic speech (OneCore and Supertonic voices, clean and pink noise, Parakeet Ultra at 1.5 per token,
    2026-11-03): services named 115 → 126 of 150 (HBO Max 21 → 28 of 50), installed names 743 → 744 of 1012, names of
    neither 53 → 53 of 100, sentences with no name 3.41 → 3.48 % WER, none inserted, decode p50 the same."""
    try:
        data = json.loads((_DATA / "app_aliases.v1.json").read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError):
        return []
    return [str(name) for name in (data.get("applications") or {}) if str(name).strip()]


KNOWN_APPLICATIONS = _known_applications()


def _application_names(with_places: bool = False) -> dict[str, frozenset[str]]:
    """Each name an application goes by in app_aliases.v1.json (its name and its aliases, as whole folded words, a leading
    article left out), mapped to all the names of that application: «notepad» → {«bloc de notas», «block de notas»,
    «bloc», «notepad»}. Equivalences of name only, as the kernel's ApplicationAliases reads them. With <with_places>
    (SETT1B) the names app_places.v1.json gives the same application in another display language join its group, as
    the kernel's ApplicationPlaces.SameApplication reads them."""
    try:
        data = json.loads((_DATA / "app_aliases.v1.json").read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError):
        return {}
    names: dict[str, frozenset[str]] = {}
    for name, entry in (data.get("applications") or {}).items():
        group = frozenset(re.sub(r"^ (?:el|la|los|las) ", " ", _words(said)) for said in
                          [name, *((entry or {}).get("aliases") or [])] if _words(said).strip())
        for said in group:
            names.setdefault(said, group)
    if not with_places:
        return names
    # SETT1B (RVAPPB18 §2d y M3): the kernel resolves an appId by the names app_places.v1.json gives the same application
    # (ApplicationPlaces.SameApplication: «Settings» is the Configuración), so «is on the list» must mean the same here.
    # Only that: these names do not say what the person said (_alias_said reads APPLICATION_NAMES): «settings» is a common
    # word («abre los settings del juego», SETT1: 4 of 6 opened the Configuración with no card, base 0 of 6). No name is added
    # to app_aliases.v1.json: the data stay the kernel's.
    try:
        places = json.loads((_DATA / "app_places.v1.json").read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError):
        return names
    for name, entry in (places.get("applications") or {}).items():
        others = [str(other) for other in (entry or {}).get("names") or [] if _words(str(other)).strip()]
        if not others or not _words(name).strip():
            continue
        forms = {re.sub(r"^ (?:el|la|los|las) ", " ", _words(said)) for said in [name, *others]}
        group = frozenset(forms.union(*(names.get(form, frozenset()) for form in forms)))
        for said in group:
            names[said] = group
    return names


APPLICATION_NAMES = _application_names()
LISTED_APPLICATION_NAMES = _application_names(with_places=True)


def _alias_said(app: str, shown: str, seen: set[str], alike: bool = True) -> bool:
    """Whether the person's words (``shown``, as _words gives them; ``seen``, its words) say another name of ``app`` in
    app_aliases.v1.json: the whole name among them, or, for a name with a word of four letters or more, each of its
    words of three or more alike one of theirs («el cromo» for «crome»; not with <alike> off, APPB12: «notitas» is
    alike «notas»). The application's names are those of the entry that names it whole, else of an entry with a name
    holding all its words («Settings» in «ms settings»)."""
    wanted = _words(app)
    names = APPLICATION_NAMES.get(wanted) or next(
        (group for said, group in APPLICATION_NAMES.items() if set(wanted.split()) <= set(said.split())), frozenset())
    for said in names:
        words = [word for word in said.split() if len(word) >= 3]
        if said in shown or (alike and any(len(word) >= 4 for word in words)
                             and all(any(_alike(word, other) for other in seen) for word in words)):
            return True
    return False


def names_app(app: str, text: str) -> bool:
    """PAN7 (answer_check rule «unclosed_name»): whether ``text`` names the application or window ``app``, as said_app
    reads a name: each of its words of three letters or more alike one of the text's, or another of its names in
    app_aliases.v1.json («el bloc de notas» for Notepad)."""
    shown = _words(text)
    seen = set(shown.split())
    words = [word for word in _words(app).split() if len(word) >= 3]
    return bool(words) and (all(any(_alike(word, other) for other in seen) for word in words)
                            or _alias_said(app, shown, seen))


def says_a_word_of(name: str, text: str) -> bool:
    """Aid «said_app» (INT36A): whether ``text`` holds a word of ``name``: one of its words of three letters or more alike
    one of the text's in spelling. An app_open whose appId has none is held (Mind._unsaid_app); a new document's title
    and text are held to it too (Mind._title_unsaid)."""
    seen = set(_words(text).split())
    return any(_alike(word, other) for word in _words(name).split() if len(word) >= 3 for other in seen)


def places_note(application: str) -> str:
    """Aid «app_places_next» (uso real 2026-10-20: seven clicks in Steam's and Epic's web-drawn windows, whose own
    addresses app_open already opens): after a click or a look there fails or is unsure, the places the application
    opens straight at, as a fact; the model chooses. Empty for an application with none."""
    listed = _places_listed(application)
    if not listed:
        return ""
    return (_t("\n[Ayuda: {0} también se abre directo en sus lugares, sin pulsar: app_open con appId «{1}» y place "
               "{2}.]").format(application, application, listed))


def opened_places_note(application: str) -> str:
    """Aid «app_places_next» (uso-109, N5): the places of the application this turn's app_open opened with no place, said
    with the next turn and not with the opening's result: in the result one of them was told as where it had opened (F26:
    «Abrí Steam en la comunidad», 8/15), and without them the next request looked at a window with nothing to press.
    Held-out (uso-109), 3 seeds: went to the place 3 → 40 of 48; only opening names no place 24 = 24; 36 other second
    requests 34 = 34. With the opening's result as it was: 10 of 48, and 15 of 24 named one."""
    listed = _places_listed(application)
    return _t("[{0} quedó abierta en el turno anterior; sus lugares se abren directo, sin mirar: app_open con appId "
              "«{1}» y place {2}.]").format(application, application, listed) if listed else ""


def _app_knows() -> list[dict[str, Any]]:
    """Aid «app_knows» (uso-109): the short facts of an application or a site that a look at its window does not give
    (app_places.v1.json «knows»: its processes, names or hosts, its text, and the date and version it was checked on
    live). Data only: this code names no application."""
    try:
        data = json.loads((_DATA / "app_places.v1.json").read_bytes())
    except (OSError, json.JSONDecodeError):
        return []
    return [entry for entry in (data.get("knows") or []) if isinstance(entry, dict) and entry.get("text")]


APP_KNOWS = _app_knows()
KNOWS_CALLS = {"app.open", "input.visible.controls", "window.active", "browser.navigate"}
KNOWS_DAYS = 180  # what was last checked longer ago than this is not said: better nothing than something old
_VIEW_PROCESS = re.compile(r"\(([\w.\- ]+), window \d+\)")


def _result_identity(observation: str, args: Any) -> tuple[str, str, str]:
    """Who a result is about, never from the person's words nor from the window in front: the process a look or an opening
    says it saw, the host of the address the call was given, and the name the call gave and the result confirmed."""
    shown = _VIEW_PROCESS.search(observation)
    process = shown.group(1) if shown else ""
    named = args if isinstance(args, dict) else {}
    try:
        facts = json.loads(observation)
    except ValueError:
        facts = None
    seen = facts.get("observed") if isinstance(facts, dict) else None
    if isinstance(seen, dict):
        process = process or str(seen.get("processName") or seen.get("process") or "")
    address = str(named.get("url") or "")
    host = (urllib.parse.urlsplit(address).hostname or "") if "://" in address else ""
    return _fold(process), host.lower(), _fold(str(named.get("appId") or named.get("application") or ""))


def knows_note(observation: str, args: Any, today: _dt.date, conv: list[dict[str, Any]]) -> str:
    """Aid «app_knows»: the facts of the application or site this result is about, beside the receipt, while they are not
    still in the conversation (a note stays in the history). Unknown, or last checked too long ago, says nothing."""
    process, host, name = _result_identity(observation, args)
    for entry in APP_KNOWS:
        known = (process and process in {_fold(p) for p in entry.get("processes") or []}) or (
            host and any(host == h or host.endswith("." + h) for h in entry.get("hosts") or [])) or (
            not process and name and name in {_fold(n) for n in entry.get("names") or []})
        if not known:
            continue
        try:
            age = (today - _dt.date.fromisoformat(str(entry.get("verified")))).days
        except ValueError:
            return ""
        told = any(entry["text"] in str(message.get("content") or "") for message in conv)
        return "" if age > KNOWS_DAYS or told else _t("\n[Ayuda: {0}]").format(entry['text'])
    return ""


# Renew al máximo (w5): the note said «el campo tiene ahora el cursor» with nothing in the result checking it; the focus
# is told only when the result reports it (a field made the text's destination with the keyboard's focus on it).
FIELD_NOTE = ("\n[Ayuda: tras el clic ya no se ve «{label}» y el resultado dice que el clic dio el foco del teclado a un "
              "campo de texto: lo siguiente que se escriba con input_text_type va ahí, sin pulsarlo otra vez.]")
FIELD_NOTE_UNCHECKED = ("\n[Ayuda: tras el clic ya no se ve «{label}»; el resultado no dice dónde quedó el foco del "
                        "teclado: no se comprobó si un campo tiene el cursor. input_text_type escribe donde esté el foco "
                        "de la ventana.]")


def field_note(observation: str, args: str | None) -> str:
    """Aid «field_focused_next» (uso real 2026-10-21, e2e del notebook: Steam's «Buscar en la tienda» pressed four times
    and «no pude escribir» told without typing): a completed click whose label is no longer on screen, as its own
    result says, is told with what the result shows of the focus: a text field with the keyboard's focus when it says
    so («focused»), otherwise that the focus was not checked."""
    try:
        facts, called = json.loads(observation), json.loads(args or "{}")
    except json.JSONDecodeError:
        return ""
    observed = facts.get("observed") if isinstance(facts, dict) else None
    label = called.get("label") if isinstance(called, dict) else None
    if (not isinstance(observed, dict) or facts.get("status") != "completed"
            or observed.get("labelStillOnScreen") is not False or not isinstance(label, str) or not label.strip()):
        return ""
    note = FIELD_NOTE if observed.get("focused") is True else FIELD_NOTE_UNCHECKED
    return note.format(label=label.strip())


# Renew al máximo (w9-dudas, falsedades F013: «abre el bloc de notas, escribe 'prueba 123' y guárdalo en … como
# prueba.txt»): the text typed into Notepad, then file_write wrote the file, and «guardé prueba.txt» was told while
# Notepad's tab stayed «Sin título». The file is what was saved; the window's text is not, and file_write never touches it.
# Replayed (dudas.py, outside the repository, 3 seeds): the answer told the window apart 0/3 → 3/3.
WRITTEN_NOTE = ("\n[Ayuda: file_write escribió {path} directo en el disco, sin pasar por ninguna ventana: lo escrito antes "
                "en «{title}» ({process}) no se guardó con esta llamada.]")


def written_note(observation: str, receipts: list[dict[str, Any]]) -> str:
    """Aid «written_not_window»: a completed file_write in a turn that typed text into a window before it says the file
    was written straight to the disk and that window's text was not saved by it (the window of the last such typing, as
    its result named it). Empty otherwise."""
    try:
        facts = json.loads(observation)
    except json.JSONDecodeError:
        return ""
    observed = facts.get("observed") if isinstance(facts, dict) else None
    if not isinstance(observed, dict) or facts.get("status") != "completed" or not observed.get("fullPath"):
        return ""
    for receipt in reversed(receipts):
        if receipt["tool"] != "input_text_type" or not receipt["completed"]:
            continue
        try:
            sent = (json.loads(receipt["observation"]).get("observed") or {}).get("sentTo")
        except (json.JSONDecodeError, AttributeError):
            sent = None
        if isinstance(sent, dict) and sent.get("title"):
            return WRITTEN_NOTE.format(path=observed["fullPath"], title=sent["title"], process=sent.get("process") or "?")
    return ""


# Aid «next_not_done» (noche R6-NB-1, sesión larga 7db8, T5): audio_app_volume_set failed with a next naming
# audio_volume, no call came after it, and the answer was «lo puse al 15» with the volume where it was.
NEXT_NOT_DONE = "\n[Ayuda: esta llamada falló y lo que dice su next no lo hizo ella.]"


# Aid «message_text_told» (MSG1, owner 2026-11-14: BAXY says the text it will send, not a summary; hub/int36h asked
# «¿Lo envías a Marta por WhatsApp?» 33 of 36 times with no word of it): a message or an email that waits for the
# person's yes, or that went or stayed written, carries in its line the text the call holds, word for word (as Google
# Assistant reads a message back before «Send», support.google.com/assistant/answer/9984245).
MESSAGE_TOLD = ("\n[Ayuda: el texto de esta llamada es «{text}»{subject}; al preguntarle a la persona o al contarle lo "
                "que pasó, cítalo entre comillas con esas mismas palabras («¿Le mando: "
                "\"…\"?», «Le escribí: \"…\"»), no lo cuentes con otras.]")
MESSAGE_TOLD_SUBJECT = ", con el asunto «{subject}»"


def message_told(arguments: Any) -> str:
    """Aid «message_text_told»: the text and subject of a message call, as the call holds them. Empty without a text."""
    if not isinstance(arguments, dict) or not isinstance(arguments.get("text"), str) or not arguments["text"].strip():
        return ""
    subject = arguments.get("subject")
    told = MESSAGE_TOLD_SUBJECT.format(subject=subject.strip()) if isinstance(subject, str) and subject.strip() else ""
    return MESSAGE_TOLD.format(text=arguments["text"].strip(), subject=told)


# Aid «vision_estimate» (uso-106, F32: a vision model wrote that a program was probably open and the answer told it as a
# fact): what a vision model says of a capture is its estimate of an image, not a reading of the
# window. What it tells as probable reaches the model marked so; which words say it is not read.
VISION_ESTIMATE = ("\n[Ayuda: esta descripción es lo que estima un modelo de visión sobre esa captura, no una lectura de "
                   "la ventana: lo que da por probable o dudoso se cuenta como probable o dudoso, y sus cifras, tal cual.]")


# Aid «read_after_navigation» (uso real 04-11: browser_navigate unconfirmed after its wait, then browser_page_read of the
# inbox it asked for, and the answer was «no pude ver si la página cargó»; banco app_contradice, 5 of 15): the read comes
# after the wait that gave up, and what it shows is what is open now, whether it is the page asked for or not.
READ_AFTER_NAVIGATION = ("\n[Ayuda: browser_navigate no alcanzó a confirmar la página en su espera, pero esta lectura es "
                         "de después: lo que el navegador muestra ahora es {url}, y eso sí lo viste.]")


def read_after_navigation_note(observation: str, earlier: list[dict[str, Any]]) -> str:
    """READ_AFTER_NAVIGATION for a page read with an address, after a navigation of the turn left unconfirmed."""
    try:
        observed = json.loads(observation).get("observed")
        url = observed.get("url") if isinstance(observed, dict) else None
        if not url or not any("user_browser_navigation_unconfirmed" == json.loads(r.get("observation") or "{}").get("error")
                              for r in earlier):
            return ""
    except (json.JSONDecodeError, AttributeError):
        return ""
    return READ_AFTER_NAVIGATION.format(url=url)


# Aid «memory_off_next» (uso-83, 3/10; encargo A4): asked «¿qué recuerdas de mí?» with the memory off, a memory call fails
# with memory_disabled and the model asked in words whether to turn it on instead of calling memory_enable (which is the
# call that asks the person, RiskPolicy.PrivacyGuardsRequiringConfirmation), and after the person's «sí» it sometimes
# said it had turned it on without calling it. The failure gets the one next that turns it on, as other failures get
# theirs: the call, who answers, and that it is not on until its own result says so. The aid turns on nothing: the
# person's «sí» is still asked by the App. Same shape as the other `next`s (Rasa/ReAct style observation hints).
MEMORY_OFF_NOTE = ("\n[Ayuda: la memoria está apagada (memory_disabled) y esta llamada no hizo nada. Si la persona quiere "
                   "que se lea o se guarde algo, lo que la enciende es {enable} {{}}: esa llamada es la que le pregunta su sí "
                   "(la App), así que no se lo preguntes tú antes en palabras. No digas que está encendida hasta que el "
                   "resultado de {enable} lo diga; un sí a una pregunta tuya no la enciende por sí solo.]")
# The person's words right after BAXY's own question in words, in a conversation where a memory call just failed off: the
# same `next`, for a «sí» that no call waits for (the App has nothing pending, so the mind cannot take it as the answer to
# a confirmation). Which question BAXY asked is not read from its words: only that it ended in «?» (OFFERED_NOTE's own
# shape) and that the memory failed as off since. It asks the person nothing and calls nothing: the model decides.
MEMORY_ON_OFFER_NOTE = ("[Nota interna, no la escribió la persona: la memoria estaba apagada (memory_disabled) y tu última "
                        "frase fue una pregunta. Si lo que dijo es un sí a encenderla, llama {enable} {{}}: la App le "
                        "pide su sí, y hasta que su resultado lo diga no está encendida ni la des por encendida. "
                        "Si dijo otra cosa, atiende eso.]")


def _memory_off(observation: str) -> bool:
    """Whether a result is the failure the memory gives when it is off (its error code, memory_disabled)."""
    try:
        facts = json.loads(observation)
    except json.JSONDecodeError:
        return False
    return isinstance(facts, dict) and facts.get("error") == "memory_disabled"


def _status_fields(observation: str) -> str:
    """RAN_LAST: a result's own state fields (its observed «…Status» keys) as it gave them, or nothing."""
    try:
        facts = json.loads(observation)
    except json.JSONDecodeError:
        return ""
    observed = facts.get("observed") if isinstance(facts, dict) and isinstance(facts.get("observed"), dict) else {}
    states = {key: value for key, value in observed.items() if key.lower().endswith("status")}
    return json.dumps(states, ensure_ascii=False) if states else ""


def _has_next(observation: str) -> bool:
    """Whether a result carries a next of its own (in observed or beside it), whatever it says."""
    try:
        facts = json.loads(observation)
    except json.JSONDecodeError:
        return False
    if not isinstance(facts, dict):
        return False
    observed = facts.get("observed") if isinstance(facts.get("observed"), dict) else {}
    told = observed.get("next") or facts.get("next")
    return isinstance(told, str) and bool(told.strip())


# Measured history (PLAN_GENERAL C2, cf29f2510): told at the third, its risk «sondeos legítimos»: a look repeated at a
# window still loading is a probe that completes each time (al máximo 7.7 compares the content too). Holdout v4 (en
# vivo: «Biblioteca» pressed 7 times in Steam, each visible_button_postread_unchanged, 50 s): a call that failed or
# stayed unsure the same way twice is told at the second; a completed one keeps the third, so a probe stays as measured.
SAME_CALL_TOLD = 3
SAME_CALL_FAILED_TOLD = 2
# Auditoría de falsedades: «ya se hizo» is the call's, never its effect's (a click that failed three times read «ya se
# hizo»): the call was made, and its result is said beside it.
SAME_CALL_NOTE = ("\n[Ayuda: {call} ya se llamó {times} veces en este turno con los mismos argumentos y el mismo "
                  "resultado ({outcome}){options}]")
SAME_CALL_OPTIONS = ("; otra vez igual dará lo mismo. Opciones: otra herramienta, otros argumentos, o decir a la persona "
                     "lo que pasó.")
# Review 2026-10-22: in a turn the App closes, the fact alone (it offered another tool beside «no admite más
# herramientas»).
SAME_CALL_CLOSED = "."
# Holdout v4 (the Steam library): a click repeated in an application of the turn that has places says them among the
# options, from the data (app_places.v1.json), as places_note does.
SAME_CALL_PLACES = (" {application} también se abre directo en sus lugares, sin pulsar: app_open con appId "
                    "«{application}» y place {listed}.")


# Aids «same_call_closes» and «look_click_cap» (w9-bucle; int10's long session of the notebook, 2026-10-23: «abre la
# calculadora», then a look and a click on «Sistema» seven times, the menu opening and closing, 35 model calls and 27.9k
# tokens until context_shrunk; same_call_next told the third look once and the model went on): a call the mind does not
# hand to the App. Its result says why, and the model answers in words from what the turn shows. Measured over the
# practice runs of both machines (10,717 turns, holdouts left out):
# - same_call_closes: the call told by same_call_next, written again as the model's very next decision with the same
#   arguments. 79 such repeats: 73 came back the same, and none of the 6 others ended in what was asked. Later in the
#   turn, after another call, it runs: E011 (calculator_window_not_found twice, app_open, then the same sum) completes.
# - look_click_cap: a click after a look the turn already had LOOK_CLICK_PAIRS times (the same look, the same content
#   seen, the same click). A second such pair came in 58 turns: 47 times the same as the first, and in 3 it did what
#   the first had not (Settings' «Sistema», Steam's «BIBLIOTECA» twice). A third came in 27: none of its clicks did
#   anything (each failed, or opened and closed the calculator's menu again) and all 27 answered that they could not.
LOOK_CLICK_PAIRS = 2
SAME_CALL_NOT_RUN = json.dumps({"status": "not_run", "reason": "this same call, with the same arguments, was already "
                                                               "made in this turn and told so above; it was not made "
                                                               "again"})
LOOK_CLICK_NOT_RUN = json.dumps({"status": "not_run",
                                 "reason": f"this click, after the same look that saw the same, was already made "
                                           f"{LOOK_CLICK_PAIRS} times in this turn; it was not made again"})
# Aid «ask_once» (uso real 2026-10-26): the person's answer to ask_user is that call's result, and the model asked the
# same question again at each answer («¿en todo el sistema o en un programa?» six times, «¿qué quieres que recuerde de
# ti?» three): one question per thing (identity: «una pregunta corta, no un interrogatorio»). A question alike to one
# already asked in the turn (ASKED_ALIKE of its letters, folded) is not asked: the model decides again, without asking.
# uso-107i (05-11, G4): the decision bench holds it against this aid (held-out «no sé» 14/20 on, 20/20 off), so it was
# replayed on turns.jsonl on the PC (82 real answers to a question, 3 seeds, today's model): the question comes back
# 42 times of 243 off, 4 on (those 4 in words, not ask_user), and the 8 real echoes and «X o X» are never asked on (21 of
# 24 samples act). A repeat is what the person complained of; a «no sé» asked again is not a wrong answer but a cheap one.
ASKED_ALIKE = 0.9
ASKED_AGAIN_NOT_RUN = json.dumps({"status": "not_run",
                                  "reason": "this question was already asked in this turn and the person's answer is "
                                            "above; it was not asked again: do with that answer what a tool can do, "
                                            "or say in one sentence that you don't do it"})
# The question the model asked in the decision after that one: no other question is asked in this turn.
ASKED_CLOSED_NOT_RUN = json.dumps({"status": "not_run",
                                   "reason": "no other question is asked in this turn; it was not asked: answer the "
                                             "person in words with what is above"})
# Uso real 30-10 → 03-11 (G4): the person's own words came back as BAXY's question («¿qué es WhatsApp?» → «¿Qué es
# WhatsApp?», «¿cómo me llamo en Discord?» → «¿Cómo te llamas en Discord?»), and the next words had to ask again. The
# shape that tells it is See et al. 2019's «partner repetition» (arXiv 1902.08654, §6.1 and appendix D: a reply's
# n-grams found in the partner's last utterance, which their best models block): here the share of the question's
# letters (folded, as ask_once reads them) that the person's last words hold in the same order (difflib's matching
# blocks), letters and not word pairs because a question turns «me llamo» into «te llamas». Measured on the 169 questions
# of turns.jsonl (15-10 → 03-11): at ASKED_ECHO or more, 10, each one the person's words back (4 of them a «¿borro…?»
# the kernel asks anyway); the first that asked for something the person had not said is at 0.74 («¿Qué juego quiere
# comprar en Epic Games?»). Not asked, the model decides again with its tools and may still ask for a datum the person
# did not give (AskBench, arXiv 2602.11199: ask only for what is missing); a second echo in the turn ends it in words.
ASKED_ECHO = 0.8
ASKED_ECHO_NOT_RUN = json.dumps({"status": "not_run",
                                 "reason": "this question repeats back what the person just said: they asked it of you "
                                           "or left it to you; it was not asked: answer it, do it with a tool or look "
                                           "it up, and ask only for a datum they did not give"})
# Encargo 119 (F10): «qué dice esto» with a window open ended in «¿Qué quieres que lea?», nothing looked at. The mind does
# not know what is in front, and the note of encargo 46, always written beside the clock, moved other decisions at the
# gate (e28-B2 8/10 → 3/10). Told only here, on a question about to be asked: no other decision reads it, as ReALM (SIGDIAL
# 2024) gives the model the screen's entities as text for these same references. The App reads the window when the words
# arrive; a title past FRONT_TITLE_CHARS is cut and says so. Measured on 26 phrases, 2 seeds: with the call and no way back
# to the question 18/48 of the questions that had to stay; the fact alone 16/22; this text 21/22, and looks 19/20 (base 1/20).
FRONT_NOT_ASKED = ("this question was not asked: when the person spoke, the window in front was {window}. If their words "
                   "ask what that window says or shows, input_visible_controls {{\"includeText\":true}} reads it; if they "
                   "ask for anything else, ask your question again as it was")
FRONT_TITLE_CHARS = 200
# Encargo 119 (G7): «cuánto saldo me queda en <app>» with that app open went to a web search, to the person's task list or to
# «no puedo ver»: a name the model does not know reads as anything but a window on this PC. A note only on a turn whose words
# name an open window (the App compares the words with the titles, NetworkEgress.Named), so no other decision reads it.
# Measured on 12 phrases with invented apps, 2 seeds: base 2/24; only the windows named 8/24; with how to read them 14/24, and 18/18 controls.
# ALR1 (owner, 2026-11-08: «Baxi, gracias… Baxi para la alarma, tipos como funcionan de Alexa»): what rings now in the
# App, told with the person's words, as a ringing alarm is the context a smart speaker answers «stop» or «snooze» in
# (Google Nest Help, «Set and manage alarms»: «Stop a ringing alarm: 'Stop'… 'Snooze for 10 minutes'»). The model reads
# what rings and decides; the words are never matched here.
RINGING_NOTE = ("[Nota interna, no la escribió la persona: ahora mismo suena o espera respuesta en este PC {rings}. Como con "
                "un despertador o Alexa, si sus palabras la contestan (dan por recibido el aviso, dicen que ya está hecho "
                "o que ya va, o piden que pare), {call} con action stop la para; si piden más tiempo o que "
                "avise de nuevo más tarde, con action snooze la pospone (inMinutes, o at con la hora; 10 minutos si no "
                "lo dicen); con su id. Sólo queda parada o pospuesta si llamas a {call}. Si piden otra cosa, sigue "
                "sonando.]")
# ALR5 (M1, the model's part): after BAXY's own question in words the rule keeps out, and the stock model, told above that
# words like «ya» or some minutes answer what rings, gave it the answer itself: «¿Te envío el correo?» → «sí, dale»
# stopped the alarm and sent nothing. Stops and snoozes nobody asked for, 3 seeds: on 10 phrases written blind 12 of 30
# with the note above, 0 with this one, and «¿La paro?» → «sí, dale» stopped or snoozed 24/24 (21 before); on the first 19
# phrases 27 of 57 → 11 (base, with the rule, 23), asked-for ones 21/21. With no note of what rings after a question, 0 of
# 57, but the asked-for ones fell to 10/24 with cancels tried. A turn after a question is read as its answer (Alexa Skills
# Kit, Dialog Interface Reference; Dialogflow ES, follow-up intents). Which question it was is the model's to read.
# ALR5's blind review: that first note («only if they name it or ask to stop it») left an acknowledgement after an
# unrelated question ringing: «Baxy, gracias, ya me levanté» after «¿Algo más?» stopped it in 11 of 30 (24 with the rule).
# This one says an acknowledgement stops it, a snooze only when asked for, and a time, minutes, a yes or a no that answer
# the question are the question's: acknowledgements 25/30, answers to the question 1 of 30 stopped, «¿En cuántos
# minutos?» → «10 minutos» set the timer 3/3 (with «más tiempo» → snooze it snoozed what rang 3/3).
RINGING_ASKED_NOTE = ("[Nota interna, no la escribió la persona: ahora mismo suena o espera respuesta en este PC {rings}. Como "
                      "con un despertador o Alexa, si sus palabras dan por recibido el aviso (agradecen, dicen que ya está "
                      "hecho o que ya va) o piden que pare, {call} con action stop la para; si piden explícitamente "
                      "posponerlo o más tiempo para eso, con action snooze la pospone (inMinutes, o at con la hora; 10 "
                      "minutos si no lo dicen); con su id. "
                      "Pero tu último mensaje terminó en una pregunta: una hora, unos minutos, un sí o un no que la "
                      "contestan son para lo que preguntaste y no tocan lo que suena (salvo que preguntaras por lo que "
                      "suena). Sólo queda parada o pospuesta si llamas a {call}.]")
# ALR1: a turn told what rings that ends in words with nothing stopped or snoozed. The stock model said «lo he parado» with
# no call (held-out bench: 12 of the stop samples): it is told the fact, once, before its words are spoken, with its tools
# (as the other checks of the answer); what it writes or calls then is its own.
RINGING_STILL_NOTE = ("[Nota interna, no la escribió la persona: tu respuesta todavía no se dijo. En este turno no se paró "
                      "ni se pospuso nada: {rings} sigue sonando o esperando respuesta. Responde de nuevo a la persona "
                      "según lo que pidió.]")
# ALR9 (VIVO9, banco de ALR7: «todavía no la apagues», «Pará, no la cortes», «Don't shut that off» stopped what rang 9 of
# 18): the model's own stop or snooze of what rings, never the acknowledgement rule's (ring_answer: no such turn is made
# only of its pieces). Read inside the whole prompt, the 4B takes the stop verb and leaves the «no» before it, as language
# models do with negation (Truong et al., «Language models are not naysayers», *SEM 2023, arXiv:2306.08189); three
# sentences in what it reads (the note, the stop clause, an example) left them stopped 6-8 of 14 (base 7). So, as SIS3
# does for a «sí», whether their words ask that of what rings is the model's to read in a closed question of its own
# (Chain-of-Verification, Dhuliawala et al., arXiv:2309.11495: a short question apart is answered better than inside the
# long context), holding only what rings, BAXY's question if its last words were one, and their words; only stop or snooze
# runs (in doubt nothing is done to what rings, the owner's rule of SIS3).
# ALR9C: asked in English with English labels, the 4B read the short ones as stop («Todavía no la apagues.», «Déjala
# sonar.»: «no la pares» read stop or snooze 2 of 16, 4 of 16 with a reminder ringing); asked in Spanish, as the mind's
# other notes are, with Spanish labels, 0 of 16 for either, and no stop or snooze read otherwise (0 of 50; sonda9c,
# sin fuente: medición propia). Each label is the kind it stands for.
RING_READ_SYSTEM = ("Lees lo que una persona le dijo a un asistente de voz mientras suena una de sus alarmas o "
                    "recordatorios. Contesta con una palabra: qué piden sus palabras sobre lo que suena.")
RING_READ_NOTE = ("Suena ahora: {rings}\n{asked}La persona dijo: «{said}»\n¿Qué piden sus palabras sobre lo que suena? "
                  "parar = que lo pares o lo apagues ahora, o lo dan por recibido (gracias, ya me levanté, ya está, ya "
                  "voy); posponer = que vuelva a sonar más tarde, o más tiempo; seguir = que siga sonando, o que no lo "
                  "apagues ni lo pares (todavía); otra = otra cosa, nada de lo que suena.")
RING_READ_ASKED = "El asistente había preguntado: «{asked}»\n"
RING_READ_KINDS = {"parar": "stop", "posponer": "snooze", "seguir": "keep", "otra": "other"}
RING_READ_GRAMMAR = "root ::= " + " | ".join(f'"{label}"' for label in RING_READ_KINDS)
# DIAX13: whether words that stop the routine being made ask for something else too (Mind._asks_more).
MORE_READ_SYSTEM = ("Lees lo que una persona le dijo a un asistente de voz mientras creaba con él una rutina, y que deja "
                    "esa rutina sin crear. Contesta con una palabra: si además pide otra cosa.")
MORE_READ_NOTE = ("La persona dijo: «{said}»\nAdemás de dejar la rutina, ¿pide otra cosa? otra = sí: una orden, una "
                  "pregunta o algo que hacer o contestar, aparte de la rutina; nada = sólo deja la rutina (cancela, "
                  "olvídalo, déjalo, ya no quiero, mejor no).")
MORE_READ_KINDS = ("otra", "nada")
MORE_READ_GRAMMAR = "root ::= " + " | ".join(f'"{label}"' for label in MORE_READ_KINDS)
RING_NOT_ASKED = json.dumps({"status": "rejected", "error": "not_asked_of_what_rings",
                             "reason": "their words do not ask to stop or snooze what rings: nothing was stopped or "
                                       "snoozed and it still rings",
                             "next": "answer what they said in words; do not say it stopped"}, ensure_ascii=False)
RING_NOT_ASKED_REFUSED = "no se paró ni se pospuso: sus palabras no lo piden"
NAMED_NOTE = ("[Nota interna, no la escribió la persona: sus palabras nombran estas ventanas abiertas en este PC: {windows}. "
              "Si preguntan por un dato que esa ventana muestra, puedes verlo: input_visible_controls con su application y "
              "includeText.]")
# Uso real 04-11 14:32 (F28): «¿X o X?» about a game, with no entry and no call of that name anywhere in the session, to
# a request for a joke about it. Whichever the person says, nothing is told apart. A question that ends in the same words
# twice with «o» between them: 2 of the 179 questions of turns.jsonl (15-10 → 04-11), this one and one with two windows of
# that name open, where the answer could not tell them apart either: reading them gives what differs. uso-127 (real use
# 05-11): any word between them was taken for the choice, so a story asked for after «¿en qué te ayudo?» got
# «¿Sobre qué cuento te cuento?» refused twice, which closes the turn in words with no way to ask, and those words came out
# as an order («Cuenta un cuento de…», 4/5, base 0/5). «o» is the grammar of offering two things, not a reading of them.
_OR = frozenset({"o", "u", "or"})
ASKED_SAME_NOT_RUN = json.dumps({"status": "not_run",
                                 "reason": "this question offers the same thing twice, so its answer would tell nothing "
                                           "apart; it was not asked: if there really are two, read them and ask by "
                                           "what differs (their titles, their accounts); if not, do what the person "
                                           "asked"})
# Uso real 02-11 21:15 (G10): BAXY offered «Diarios de Vampiros» in its question and the person said «dime un cuento»; the
# words reached the model as the question's answer, and it played the offer. Aid «answer_or_new»: the answer says it may
# be a new request, as a dialogue state tracker reads each person's turn beside the system's last one to decide which
# intent is active (Schema-Guided Dialogue, arXiv 1909.05855, §5.1). Aid «offer_unanswered»: a form's requested slot is
# filled only by an answer that holds it, and otherwise its action is rejected and the conversation handles the
# digression (Rasa, «Writing Stories / Rules for Unhappy Form Paths», ActionExecutionRejection); here, a call with an
# effect whose value only BAXY's question said, the person's words of the turn never, does not run once, and the model,
# told so, decides again: whether «sí» or «esa» chose it is its reading (identity: no interrogation, no guessing).
ANSWERED_NOTE = ("\n[Nota interna, no la escribió la persona: es lo que dijo tras tu pregunta; puede contestarla o ser "
                 "un pedido nuevo, y si es un pedido nuevo, atiende ese y deja lo que ofrecías.]")
# Aid «choice_left» (encargos 46 and 46c): offered three things in words («¿qué te tinca?») and told to choose itself, the
# model asked the same again or said it cannot choose for the person. The words after BAXY's own question in words get a
# note as those after ask_user's do (ANSWERED_NOTE), which also names the choice left to BAXY: dialogue state tracking
# writes it as a filled slot, «dontcare» (DSTC2, Henderson et al., SIGDIAL 2014; MultiWOZ, arXiv 1810.00278), read beside
# the system's last act (Schema-Guided Dialogue, arXiv 1909.05855). Whether they follow a question is told by the shape of
# BAXY's last message (a question mark), never by the person's words. Held-out pairs, 5 seeds, AMD server: after an offer
# 30/40 -> 35/40. The same reading as a sentence of rule 3 (encargo 46) also helped after ask_user, but any change of the
# system prompt moved the decisions at the edge of the decision bench (e28-B2 8/10 -> 1-3/10, or R09 and e35-H-R09a down
# with a shorter sentence); this note is only in a turn after BAXY's question, so the bench does not move; the clause in
# ANSWERED_NOTE gained one pair after ask_user and lost another (30/40 both), so ANSWERED_NOTE stays (INFORME_46b).
# uso-107 (S08): after an open question that offered nothing («Buenas tardes, ¿en qué te ayudo?»), that note had a whole
# request with its datum read as an answer to weigh, and the model asked for what it said: «en el traductor escríbeme en
# el cuadro "dónde queda la estación"» → «¿Qué texto quieres que escriba?», 0/5 against 5/5 after the same greeting
# without «?» (S08-saludo0, -saludo3, D4: 0/15 → 15/15 with the aid off). It says now what to do, not what the words may
# be: a request is attended as any other, a choice left is made. Cases after a question of BAXY's in words (tras_saludo
# and the held-out tras_pregunta_abierta, 5 seeds, the same day): 110/140 → 130/140, controls 59/75 → 61/75 (the
# choices left to BAXY 25/30 → 30/30). «hazlo con lo que dice» alone, without «pregunta sólo un dato que no dé», lost 8
# of 30 controls that lack a datum. uso-107i: without «si la contesta, sigue con eso», a «sí» that repeats what it agrees to
# read as a new request and got told done with nothing to do (u92-H5 10/10 → 5/10); with it, and «si pide algo completo,
# hazlo; si le falta un dato, pregúntalo» for what was in parentheses, u92-H5 9/10, u107-QB1 7/10 → 9/10, u107-QB5 4/10 →
# 8/10 (10 seeds; the same day's other wordings lost the requests or the controls). What it still costs: u107-QB6
# («escrivelo en el cuadro de busqueda», no datum) 7/10 → 1/10, typing those words.
CHOICE_ANSWER = "si te deja la elección a ti, elige tú, hazlo y di qué elegiste"
OFFERED_NOTE = (f"[Nota interna, no la escribió la persona: tu último mensaje terminó en una pregunta. Si lo que sigue "
                f"la contesta, sigue con eso; si pide algo completo, hazlo; si le falta un dato, pregúntalo; "
                f"{CHOICE_ANSWER}.]")
# H-020 (DIAX12 F3, DIAX14): «pon <canción> en YouTube» → the video plays, BAXY asks «¿Te gustaría que busque otra
# canción?» → a short «para …» asking to stop the song: read beside that note, «para» answered the question and the
# video was played again 15 of 30 (6 bodies of the mind × 5 seeds, Qwen3.5-4B; 9 of 20 in DIAX12), once with «Lo he
# pausado» while it played; without the note it paused 30 of 30, but the note is what the batteries above need. Other
# wordings measured on the same bodies lost more (with «puede contestarla o ser un pedido nuevo que no tiene que ver»:
# 30 of 30 played again; quoting the question: 10 of 30). What the question followed is told beside it instead: the call that ran last in its turn and the
# state fields of its result (the receipt's own «…Status» keys), as the result gave them: 0 of 30 played again, every one
# a media_control pause or stop. Only a result that gives such a state: told after any call that completed (the bare
# name, «Lo último que corrió: app_close.»), a «Sí.» to «¿Necesitas algo más?» after closing an app started a new
# conversation 6 of 6 where the note alone asked what else (CIE4's sequence and its held-out, DIAX14). Dialogue state tracking keeps the system's last act and the state it left as slots read
# with the user's next turn (Schema-Guided Dialogue, arXiv 1909.05855, §3; MultiWOZ, arXiv 1810.00278). A question with no
# call in its turn (the greetings and open questions the note was measured on) reads the note byte for byte as before.
OFFERED_HEAD = "tu último mensaje terminó en una pregunta."
RAN_LAST = " Lo último que corrió: {call} ({states})."
# MOD3: the words-only answer was a call written as text (Mind._next): told so, once, where the model reads.
TEXT_CALL_NOTE = ("[Nota interna, no la escribió la persona: tu respuesta fue una llamada a una herramienta escrita como "
                  "texto; no se ejecutó y la persona no la oyó. Ahora no puedes usar herramientas: respóndele con "
                  "palabras.]")
OFFER_NOTE = ("[Nota interna, no la escribió la persona: {call} no se ejecutó. Usaba {values}, que sólo dijiste tú en "
              "tu pregunta; la persona no lo repitió. Si lo que dijo elige eso, vuelve a llamarla; si pide otra cosa, "
              "haz lo que pide ahora.]")
# Aid «say_once» (uso real 2026-10-26): the same words came back turn after turn (the same greeting three times, the
# same «¿te refieres a algo más?» to whatever followed; after searches that all failed, the answer of the turn before
# as if they had found it). An answer that is BAXY's last answer again, letter for letter, in a turn where no call
# completed, is written once more with this note, words only.
SAID_AGAIN_NOTE = ("[Nota interna, no la escribió la persona: ibas a responder exactamente lo mismo que tu respuesta "
                   "anterior. No la repitas: responde a lo que dice ahora la persona, con otras palabras.]")
# Aid «dated_search» (feria 2026-10-27): after «conversación nueva» the model answered every question about something of
# a given year from memory (mundial 2022 «Francia», Copa América 2021 «Chile», Balón de Oro 2023 «Mbappé»: 3 of 5 wrong);
# a sentence in rule 5 alone did not hold past a few answers from memory in a row. The question with one number, a year,
# or a curiosity asked for, answered in words with nothing looked at, is decided once more with this note; the model still
# chooses.
DATED_NOTE = ("[Nota interna, no la escribió la persona: pide un dato concreto (de un año, una curiosidad o algo con "
              "nombre propio), y esos datos de memoria se confunden. Búscalo con web_search y responde con lo que "
              "encuentres.]")
# Aid «unsure_fact» (DIAX3, F1 of the owner's use 2026-11-16: «quién es X?» of a cartoon → a character, a series and its
# author made up, with no call, twice; its doubt read 1.0 because it reads only whether to call, p(call) 0.000). The
# decision's own token probabilities, asked for its doubt (no other pass), tell what the model chose among others nearly
# as likely: a figure, or a name (a capital past the start of a sentence), written with p < UNSURE_FACT_P is a datum it
# did not know. Such low-confidence concepts carry the hallucinations; validating them by retrieval cut GPT-3.5's from
# 47.5 % to 14.5 % (Varshney et al. 2023, «A Stitch in Time Saves Nine», arXiv 2307.03987), and token probability is
# SelfCheckGPT's grey-box baseline (Manakul et al. 2023, arXiv 2303.08896). So an answer in words with such a datum, in a
# turn that read nothing, is not said: the model writes a web_search itself (_look_up_first, as «dated_search») and
# answers from what it brings. Only the shape of the words is read, never what was asked. Told those words in a note
# instead, the model wrote another made-up answer 5 times of 5 and searched none (INFORME_DIAX3.md, F1). The named_fact
# aid for these answers waits for System One, which the App does not start (MindRuntimeDiscovery): it never ran.
UNSURE_FACT_P = 0.2
UNSURE_FACT_WORDS = 4
_OPENS_SENTENCE = re.compile(r"(?:^|[.!?¡¿:;\n\"«(*])\s*$")


def unsure_fact_words(reply: dict[str, Any] | None) -> list[str]:
    """Aid «unsure_fact»: the words of a reply in words that hold a token written with p < UNSURE_FACT_P and shaped as a
    datum (a figure, or a capital past the start of a sentence), whole and once each, at most UNSURE_FACT_WORDS; none
    without the reply's token probabilities."""
    try:
        content = reply["choices"][0]["logprobs"]["content"]  # type: ignore[index]
    except (KeyError, IndexError, TypeError):
        return []
    text, spots = "", []
    for token in content or []:
        piece = str(token.get("token", ""))
        word = piece.strip()
        logprob = token.get("logprob")
        if word and logprob is not None and math.exp(logprob) < UNSURE_FACT_P:
            begins = piece[:1].isspace() or not text or not text[-1].isalnum()
            before = text.rstrip() if piece[:1].isspace() else text
            if any(ch.isdigit() for ch in word) or (begins and word[0].isupper() and not _OPENS_SENTENCE.search(before)):
                spots.append(len(text) + len(piece) - len(piece.lstrip()))
        text += piece
    words: list[str] = []
    for at in spots:
        found = next((m.group(0) for m in re.finditer(r"[^\W_][\w'-]*", text) if m.start() <= at < m.end()), "")
        if found and found not in words:
            words.append(found)
    return words[:UNSURE_FACT_WORDS]


def _said_words(text: str) -> set[str]:
    """The person's words, folded, of four letters or more."""
    return {_fold(word) for word in _WORDS.findall(text) if len(word) >= 4}


def _named_back(text: str, content: str) -> set[str]:
    """Aid «unsure_fact»: the person's words (folded, four letters or more) that the answer writes with a capital in a
    sentence that is not a question, at a sentence's start too: the answer tells something of a name the person said
    («pancracio» → «Pancracio es…»). A story or a joke asked for names others (DIAX3 control: «inventa un cuento…» made
    up its characters, 0 of 5 with this, 3 of 5 searched without it)."""
    said = _said_words(text)
    told =" ".join(sentence for sentence in _TOLD.findall(content) if not sentence.rstrip().endswith("?"))
    return said & {_fold(word) for word in _WORDS.findall(told) if word[0].isupper()}


def _values_text(raw: Any) -> str:
    """PRIV2: what a call's arguments or a result's JSON hold, as text: its text values, never its keys; text that is no
    JSON as it is."""
    try:
        value = json.loads(raw) if isinstance(raw, str) else raw
    except json.JSONDecodeError:
        return str(raw)

    def leaves(node: Any) -> list[str]:
        if isinstance(node, dict):
            return [text for item in node.values() for text in leaves(item)]
        if isinstance(node, list):
            return [text for item in node for text in leaves(item)]
        return [node] if isinstance(node, str) else []  # PRIV3 (RVS39 B2): true, false or a number is no word it gave
    return "; ".join(leaves(value))


def _opened_alike(text: str, content: str) -> set[str]:
    """Aid «check_no_source» (LIM12E, RVS36 A3): the folded word the person's words and the answer both open with, or
    none: «hola…» → «¡Hola!…» echoes the greeting, it names nothing back (16 of 20 greetings took a round more on
    LIM12D's bench). Only the form: «qué es cola cao» → «Cola Cao es…» and «busca cuánto dura…» → «Dura…» open apart."""
    first = [next(iter(_WORDS.findall(words)), "") for words in (text, content)]
    return {_fold(first[0])} if first[0] and _fold(first[0]) == _fold(first[1]) else set()


_YEAR_ALONE = re.compile(r"^\D*(?<!\d)(?:1[5-9]|20)\d\d(?!\d)\D*$")
# A curiosity asked for (feria 2026-10-27, «cuéntame un dato curioso…» from memory: «el estribo, en el pie»).
_CURIOUS = re.compile(r"\b(?:datos? curios[oa]s?|curiosidad(?:es)? (?:de|del|sobre|acerca)|algo curioso|fun facts?)\b")
_ASKS = re.compile(r"^\W*(quien|que|cual|cuales|cuando|cuanto|cuantos|cuantas|donde|como|who|what|which|when|how|where)\b")
# Aid «named_fact» (feria 2026-10-27): what a local brand is, answered in words from memory as another kind of
# product, with no doubt to read (p_call 0.05). Words that repeat a name the person wrote with a capital, past the start
# of a sentence, say something of a thing with a name of its own: a form, not what was asked. System One judges then,
# between those words and web_search, what the person asked for; only its web_search is looked up (_look_up_first).
# PC-L, decision v11 2026-10-27: a capital, the letters of an acronym or what was opened, said with a name, went to the
# web as well; only a question about what or who the named thing is, or asking to be told of it, is judged: at the
# start, after a sentence or a comma, or after one word (by voice there is seldom a comma: «oye qué es…»).
_ABOUT = re.compile(r"(?:^|[,;:.!?])\W*(?:[^\W\d_]+ )?(?:(?:que|quien(?:es)?) (?:es|son|era|eran|fue|fueron)"
                    r"|(?:hablame|cuentame) (?:de|del|sobre|acerca)|que sabes (?:de|del|sobre)|conoces"
                    r"|(?:what|who)(?:'s| is| are| was)|tell me about|do you know)\b")
_SENTENCES = re.compile(r"[.!?¿¡:;\n]+")
# PRIV4 (RVS41 A9): where a sentence of BAXY's opens, for its first word, which is no name memory gave: never after a colon
# or a new line («Tus primos: Telmira y…»).
_SAID_SENTENCES = re.compile(r"[.!?¿¡]+")

_WORDS = re.compile(r"[^\W\d_][\w'&-]*")
_PARTS = re.compile(r"[^\W\d_]+")


def _text_names(text: str, starts: bool = True) -> set[str]:
    """PRIV2: the names in a text memory gave, as the guards compare them: of its words, folded, the parts of four letters
    or more written with a capital (PRIV3, RVS39 A7). ``starts``: whether the word that opens a sentence counts (PRIV3,
    RVS39 A4: not in what BAXY said)."""
    named = (_WORDS.findall(text) if starts else
             [word for sentence in _SAID_SENTENCES.split(text) for word in _WORDS.findall(sentence)[1:]])
    return {_fold(part) for word in named for part in _PARTS.findall(word) if len(part) >= 4 and part[0].isupper()}


def _parts(text: str) -> set[str]:
    """PRIV3 (RVS39 A7): the parts of a text's words, folded, of four letters or more, as the names memory gave are kept
    («Telmira's», «Telmira-Brumavel» → telmira, brumavel)."""
    return {_fold(part) for part in _PARTS.findall(text) if len(part) >= 4}
_TOLD = re.compile(r"[^.!?]+[.!?]*")


def _asked_about(text: str) -> str:
    """The folded word that closes a question about what or who something is (_ABOUT), when it is a few words long;
    empty otherwise. PC-L, decision v6 2026-10-27: the author of a book named before, or a word in a language, went to
    the web: the named thing has to be what is asked about («qué es el jugo X», not «quién es el autor» of X)."""
    folded = _fold(text)
    about = _ABOUT.search(folded)
    if about is None:
        return ""
    clause = _WORDS.findall(re.split(r"[,.;:!?¿¡]| (?:y|e|o|and|or) ", folded[about.end():], maxsplit=1)[0])
    return clause[-1] if 0 < len(clause) <= 4 else ""


SAME_CALL_REFUSED = "no se ejecutó: la misma llamada otra vez tras el aviso"
FLIP_REFUSED = "no se ejecutó: deshacía lo que otra llamada de este turno ya había hecho"


def flip_not_run(before: dict[str, Any], now: dict[str, Any]) -> tuple[str, str]:
    """The result and the facts line of a call «flip_closed» did not make: that it did not run, the values it would have
    set (notMade) and the ones the earlier call of the turn set, which stay (stays). Uso real 2026-11-03 03:31:34: muted
    false ran, muted true was not made, and the answer told them the other way round («lo dejé silenciado… luego lo volví
    a activar»), the result saying only that a call was not made. Anthropic, «Writing effective tools for agents»: a
    result gives the agent the high-signal context it acts on, not a bare status."""
    turned = [k for k in now if isinstance(now[k], bool) and now[k] != before.get(k)]
    stays = {k: before[k] for k in turned}
    result = json.dumps({"status": "not_run", "reason": "this call would turn back what an earlier call of this turn "
                                                        "set; it was not made, and what that call set stays",
                         "notMade": {k: now[k] for k in turned}, "stays": stays}, ensure_ascii=False)
    return result, FLIP_REFUSED + _t("; sigue ") + ", ".join(f"{k}={json.dumps(v)}" for k, v in stays.items())
# Feria 2026-10-27 (the same volume set four times in a row, the last three «unchanged»): a call that acted and came back
# unchanged in this turn showed that making it again changes nothing; the same call again is not made, and its result
# is the first one's. One that changed something each time (a key, a digit) runs again.
UNCHANGED_NOT_RUN = {"status": "not_run", "reason": "this same call, with the same arguments, already came back "
                                                    "unchanged in this turn; it was not made again: its first result "
                                                    "is in «earlier»"}
UNCHANGED_REFUSED = "no se ejecutó: la misma llamada ya había vuelto sin cambios en este turno"
# Aid «effect_done» (REPE1; VIVO9 R6, cand-166 with 32.768 cells): the 4B wrote the same «create a reminder» fifteen
# times in one turn, all fifteen ran (fifteen reminders) and it answered «¡Listo!». The repeat aids above compare the
# result too, and a call that creates something never comes back the same (its own time, its own id). A call with an
# effect whose catalog says that making it again adds nothing (catalog.configure «addsOnRepeat»: false), with the same
# arguments as one that completed in this turn of the person and no other call that acted since, is not made again: its
# result is the first one's. A step that adds (a key, a track, a new document) declares it and runs every time; a
# catalog that says nothing holds nothing. The first refusal leaves the turn's tools open, a second one ends them.
# RVR1 A1: what is said is how the first one ended, as its own facts line said it (read back, or only sent), never more.
# REPE1 (RVR1 phrase «crea dos tareas iguales», 10 of 10 with one made): the model made up why the second was not made
# («no se pueden crear dos tareas idénticas», «se duplicó automáticamente»); the reason is said as it is: BAXY does not
# repeat in one turn the same call with the same arguments.
EFFECT_DONE_NOT_RUN = ("not made: BAXY does not repeat, in the same turn, a call with the same arguments as an earlier "
                       "one that nothing has changed since; the earlier one ended «{ended}», and what there is is what "
                       "it made (times made in this turn: {n}); its result is in «earlier». The person can ask again in "
                       "their next words if they want it once more")
# «Dos iguales» asked on purpose (DI01, DI03: «como las notas tienen que ser únicas», «el segundo intento se repitió
# automáticamente»): with the reason alone the 4B still gave one of its own; what it tells the person is said too, as
# the App's OffHeldNext does.
EFFECT_DONE_NEXT = ("tell the person how many were made; the one not made again is only BAXY's own rule of not "
                    "repeating the same call in a turn: nothing failed and no application refused it, so give no other "
                    "reason; if they want one more, they can ask for it in their next words")
EFFECT_DONE_REFUSED = ("no se ejecutó: BAXY no repite en el mismo turno la misma llamada con los mismos argumentos; la "
                       "anterior acabó «{ended}» y lo que hay es lo que hizo ella (veces en este turno: {n})")
# What acted, for «effect_done» and «effects_counted» alike (RVR1 A8): a result that says it changed something (read
# back, sent, or ended without a check); an output alone, or «already so», changed nothing.
ACTED = ("readback", "delivered_only", "none", "query_words_none")
# The calls the model wrote after a refused one in the same message, when the turn's tools stay open: not made either.
NOT_RUN_BEHIND = json.dumps({"status": "not_run", "reason": "a call before this one in the same message was not made, "
                                                            "so this one was not made either; the turn goes on: make it "
                                                            "again if it is still needed"})
LOOK_CLICK_REFUSED = f"no se ejecutó: la misma mirada y el mismo clic ya iban {LOOK_CLICK_PAIRS} veces"
# Aid «close_unsaid» (feria 2026-10-27, «abre el bloc de notas y escribe …», 3 of 4 runs, the base too): after typing
# and a look, a click on «Cerrar» and on the «Sí» of what it asked, and the Notepad the person was shown closed. A click
# whose label closes or quits, in a turn whose words say nothing of closing, is not handed to the App.
CLOSE_NOT_RUN = json.dumps({"status": "not_run", "reason": "the person did not ask to close anything; this click on "
                                                           "what closes was not made"})
CLOSE_REFUSED = "no se ejecutó: la persona no pidió cerrar nada"
# GUA6/GUA7: the dialog a close left waiting, told in that close's own result when the receipt brings it (closePrompted,
# stillOpen, dialog: the window that asked and its buttons; close_dialog.closed_dialog), as RINGING_NOTE tells what rings:
# data, and the call that presses a button (only when the profile has it). Measured (GUA6, Radeon, sec_gua6_1/2): with
# the data alone the 4B closed again or answered in words («cancela» 0/2); naming the call, 2/2. The same note at every
# turn's start moved the controls («déjalo, abre el Bloc…» 0-1 of 2, base 2/2), so it is said once, here. GUA8: facts
# only. The note stays in the conversation the next turns read, and «Si sus palabras piden otra cosa, hazla como siempre»
# (GUA6) made the 4B act on «espera un momento» (baxy_settings_set proposals 30m, 7 of 10, base 0; p_call 0.12 → 0.32);
# without it, 0 of 10 (Radeon, sec_gua6_3). WIN7 (RVQ28 Q1): the window by the field that holds it, or by the close's own
# appId, never by its title, which a page or a document sets (WIN6 took it out of the click's next; here it came back,
# in a note): the title stays in its field.
DIALOG_NOTE = ("[Nota interna, no la escribió la persona: {window} sigue abierta con su propio cuadro esperando "
               "respuesta. Botones: {buttons}{press}{undone}{cancel}.]")
DIALOG_WINDOW_WAITING = "la ventana de dialogWaiting.window"
DIALOG_WINDOW_CLOSED = "la ventana de «{app}»"
DIALOG_PRESS = "; cada uno se pulsa con {click} y su label"
# GUAR2 (GUAR1: «no lo guardes, ciérralo así» pulsó Cancelar 9 de 10 al dejar el Cancelar sin sí; en la 1.5.6, 0): the
# receipt tells which of the dialog's buttons is its Cancel (Windows' contract, IDCANCEL: «dialog.cancel») and which ones
# the kernel holds because they cannot be undone («dialog.cannotBeUndone»: RiskPolicy of that click), and the note says
# what each does to the close, as data. Measured (sonda directa al 9281, 10 semillas por frase): with the list of buttons
# alone, or with what Cancel does alone, the 4B pressed Cancel 9-10 of 10 and closed again; with «No guardar sigue con el
# cierre y no se puede deshacer; Cancelar cancela el cierre», «No guardar» 10 of 10. What the buttons are called, the
# words of the dialog, and what the others do (Guardar y Sí «siguen con el cierre») did not move it. The wording is
# fragile (30 flows each, the same dialog): «Cancelar cancela el cierre» 30 of 30 «No guardar»; with «: X sigue abierto»
# 27 of 30; «sin cerrar» 1 of 30; without the Cancel clause 12 of 30.
DIALOG_UNDONE = "; «{undone}» sigue con el cierre y no se puede deshacer"
DIALOG_CANCEL = "; «{cancel}» cancela el cierre"
DIALOG_BUTTONS_UNREAD = "no leídos"
# GUA6: after «Cancelar» the 4B said «Word se cerró sin guardar» with ownerOpen true in the receipt (2 of 5): the click's
# own facts (label, dialogClosed, owner, ownerOpen), in words. GUA7 (RVT1 G6): ownerOpen is read up to 3 s after the dialog
# went (WindowsVisibleControlAdapter.OwnerFateReads), so «sigue abierto» holds for an application slow to exit; measured
# (GUA7, Radeon): «seguía abierto al leerlo, justo después» left the 4B saying «Word está cerrado» after «Cancelar».
# WIN7: the window by its field (owner), as DIALOG_NOTE names it.
DIALOG_PRESSED_NOTE = ("[Nota interna, no la escribió la persona: se pulsó «{label}»; el cuadro ya no está; la ventana de "
                       "owner {fate}.]")
# SEG21 (VIVO15 q614, «Paint ya se cerró» 9 of 14 after «cancela» and the yes to «Cancelar», with that note told): the
# 4B read the close the person had asked for as done (the same requests resent with no note, or with no fate of the
# dialog: 14 to 19 of 20). When the button pressed is the Cancel the close's own result named of that window's dialog
# (dialog.cancel) and the window is still open, the note says what became of that close: by form, the label and the
# window compared, never the words (bank, two blind judges: 12 → 0 of 18). SEG24 (VIVO17, 3 of 11 «Cancelado, el cuadro
# sigue abierto» with the dialog gone): the earlier result of that conversation reads ««X» sigue abierto con su propio
# cuadro esperando respuesta», and with a bare «X» (a window titled «cuadro_…») the 4B joined «sigue abierto» to the
# dialog (bank, the live conversation resent: 14-15 of 20). The window is named as a window, and the dialog's fate goes
# apart, as the one that result gave as waiting (0 of 20).
DIALOG_CANCELLED_NOTE = ("[Nota interna, no la escribió la persona: se pulsó «{label}» en el cuadro del cierre: el cierre de "
                         "la ventana de owner quedó cancelado; esa ventana sigue abierta. El cuadro, que el resultado "
                         "anterior daba esperando respuesta, ya no está.]")
DIALOG_OWNER_OPEN = "sigue abierta"
DIALOG_OWNER_GONE = "ya no está abierta"
# Aid «dialog_close_again» (GUA7, RVT1 G1): while the dialog of a close the App checked at the turn's start is waiting,
# the same close (app.close or app.restart with that close's appId) is not sent again: the application already asked,
# and closing it again stops at the same dialog. The result says so, with the dialog's buttons; a close of anything else
# runs as always. By form (the call's own argument against the earlier close's), never by the person's words. With the
# call that presses a button, as DIALOG_NOTE says it (only when the profile has it): measured (GUA7, Radeon), with the
# fact alone the 4B answered «no, cancela» in words and pressed nothing (0 of 6). WIN7: the window by the close's own
# appId (the one this call repeats), never by its title.
DIALOG_CLOSE_AGAIN = ("this application's close already stopped at its own dialog, which was still waiting when this "
                      "turn began (the window of «{app}», buttons {buttons}{press}); the same close was not sent again")
DIALOG_CLOSE_AGAIN_PRESS = "; each one is pressed with {click} and its label"
DIALOG_CLOSE_AGAIN_REFUSED = "no se envió: ese cierre ya espera en el cuadro de la aplicación"
# Minimizing too: after «ahora escribe debajo la fecha de hoy» a click on the window's «Minimizar» (1 of 3 runs).
_CLOSES = re.compile(r"^\W*(?:cerrar|close|salir|exit|quit|minimizar|minimize)\b")
_CLOSE_SAID = re.compile(r"\b(?:cierr\w*|cerr\w*|clos\w*|sal|salir|sali\w*|quit\w*|exit\w*|minimi\w*)\b")
# Aid «unopened_app» (feria 2026-10-27, case 13, «escribe en el bloc de notas hola quién eres» with Notepad not open; a
# live test the same day): the model typed with no window and the text went to whatever window was in front, BAXY's at
# the fair, a window of the person's own in the live test (its receipt said sentTo that window, completed). A typing or a
# key with no window and no field, in a turn whose words name an installed application (catalog.configure's, self.names)
# that no completed call of the turn opened, focused, resolved or acted on, is not handed to the App: its result says so,
# as data, and the model decides again with its tools. Once per turn: a name of the catalog may be a plain word of what
# was said («el cursor», «un correo»), so the model's next typing or key runs as it is.
# PC-L, decision v6 2026-10-27: «escribe … donde tengo el cursor» was held for an app named Cursor and the model opened
# it. A name is where the text goes only said as a place: after «en», «in», «on», «into», «a(l)», «del» or «dentro» and up
# to three words («en un documento de …»); the name's own words are marked \0 in the folded words before the search.
_PLACE = re.compile(r" (?:en|in|on|into|al|a|del|dentro)(?: [^ \0]+){0,3} \0 ")
WRITES_TO_FRONT = frozenset({"input_text_type", "input_key_press"})
OPENS_WINDOW = frozenset({"app_open", "window_focus", "window_resolve"})  # and any completed call that is not a read
TARGET_ARGUMENTS = ("window", "windowId", "index")  # a window, or the field of the last look: not the window in front
UNOPENED_REFUSED = "no se ejecutó: la ventana de la aplicación nombrada no se había abierto ni enfocado en este turno"
UNSEEN_REFUSED = "no se ejecutó: ningún resultado había mostrado la ventana adonde iba"


# I9 (I7's blind judge, A2-TY3 seed 1): a held typing told only where it would go («with no window this call goes to the
# window in front», and that window by name) was answered «I typed hello in Notepad». The App's own typing and key
# results say in «delivered» whether the keys reached a window (WindowsDesktopInteractionAdapter); a held one says it
# too, false, and its reason says first that nothing was typed or pressed, then where the call would have gone. I9 bench
# (forced held typings, blind judge): such a claim right after the hold, 9 of 173 answers before, 0 of 165 after;
# «delivered» alone left 3 of 88, and «this call was not made» first without the sentence on what was typed, 1 of 91.
NOT_DELIVERED = "this call was not made: nothing was typed or pressed in any window. "


def _not_delivered(reason: str, **given: Any) -> str:
    """A held typing or key's result: not run, nothing delivered, why, and the data it names."""
    return json.dumps({"status": "not_run", "delivered": False, "reason": NOT_DELIVERED + reason, **given},
                      ensure_ascii=False)


def unopened_not_run(applications: list[str]) -> str:
    """The result of a typing or a key held by «unopened_app»: why, and the applications the person's words name."""
    return _not_delivered("The person's words name this application, and no call of this turn opened or focused its "
                          "window: with no window this call would have gone to whatever window is in front. If the "
                          "text is for that application, open it first with app_open (or bring it to the front with "
                          "window_focus) and write there; if it is not where the text goes, make the call again",
                          application=applications)


# I7 (AMD A2, 06-11, TY1-3 and KP1: 12 of 12 samples): «escribe … en la ventana de <app>», the app neither installed nor
# open and another window in front, was typed at once with no look: with no window, into the window in front; or with a
# window number no result had shown («window»: 1, which the schema takes). A window no result showed is the form compared,
# never the words: a window number absent from every result of the conversation, or, with no window, the window in front
# as the App read it when the words arrived (encargo 119) when no result showed its process or title and no call of the
# turn acted. Once per turn, with «unopened_app»: the model's next typing or key runs as it is.
_SHOWN_WINDOW = r"window\w*\W{{1,4}}{number}(?!\d)"
NOT_RUN_MARK = '{"status": "not_run"'  # a result the mind wrote for a call it did not make: nothing it shows was seen
# I12 (R4's review of I9, A3): the title or process in front was found as any whole word of any result, so the «"code"» of
# a web search showed VS Code (process «Code») and a typing for an app that is not there went into it. A window is shown
# by the fields that name a window in a result (window_active, window_resolve, app_open, a typing's sentTo), or by the
# form a look writes it in: «title» (process, window N). I13 (R5's review of I12, R5-3 and R5-6): only in the result of
# a call that completed. A lookup that failed found nothing under the name looked for, and listed every window open, the
# one in front among them (WindowControlHandlers.Candidates: «resolve it again by its process»): «escribe hola en la
# ventana de Zumbalo» was looked for, and the typing with no window that followed went into the window in front unheld.
# A failed audio call names the person's browser («personBrowser») the same way, and showed its window.
WINDOW_FIELDS = {"title": "title", "windowTitle": "title", "process": "process", "processName": "process"}


def _shows_window(front: dict[str, Any], contents: list[str], completed: bool = True) -> bool:
    """Whether the result of a call that completed names the window in front by its title or its process, in a field
    or in the form of a look; with ``completed`` false, any result does (one that failed, or the mind's own not_run)."""
    wanted = {key: _fold(str(front.get(key) or "")) for key in ("title", "process")}
    title = str(front.get("title") or "").strip()
    cut = title[:FRONT_TITLE_CHARS] + "…" if len(title) > FRONT_TITLE_CHARS else title
    written = [f"«{_fold(cut)}»"] if title else []
    if wanted["process"]:
        written.append(re.compile(rf"» \({re.escape(wanted['process'])}[,)]"))

    def shows(node: Any) -> bool:
        if isinstance(node, dict):
            return any(isinstance(value, str) and WINDOW_FIELDS.get(key) and wanted[WINDOW_FIELDS[key]]
                       and _fold(value) == wanted[WINDOW_FIELDS[key]] or shows(value) for key, value in node.items())
        if isinstance(node, list):
            return any(shows(value) for value in node)
        if isinstance(node, str):
            text = _fold(node)
            return any(form in text if isinstance(form, str) else form.search(text) for form in written)
        return False

    for content in contents:
        try:
            node = json.loads(content.split(TURN_FACTS, 1)[0])
        except json.JSONDecodeError:
            continue
        # A completed result is kept without its status (_deduplicated: its facts line says it); any other keeps it.
        if isinstance(node, dict) and (not completed or node.get("status", "completed") == "completed") and shows(node):
            return True
    return False


# I12 (R4's review of I9, A1): after the hold the model looked at the window in front by the name the hold gave it and
# typed there (Ctrl+S into Notepad for «el documento de Lumitrak»), the hold being once per turn. The way out is said, and
# the model decides with the person's words (no reader of them here): a window their words name is looked at by its name,
# and one no look shows is not open, so nothing is typed in this one. As DeAction (Ning et al., ICML 2026, arXiv
# 2602.08995) answers a misaligned action before it runs: «structured feedback to guide agents toward corrected,
# task-aligned behavior», not only a block. Measured with the model (I12 bench, held typings forced, 64 cases with 30
# held-out of another hand, 3 seeds): typed or pressed for an app that is not there 79/111 → 64/111, a window number
# nobody showed 6/36 → 2/36, the window in front wanted 23/24 → 23/24; unforced (i7 cases, 5 seeds) «escribe/pulsa» with
# the window in front 34/50 → 39/50, «… en <app que no está>» 40/50 → 37/50. Wordings that held more (79 → 24-43/111)
# cost the window in front 5 to 10 of 24 (answered «no vi la ventana»): not taken.
def unseen_window_not_run(window: Any) -> str:
    """The result of a typing or a key held by «unopened_app» for a window number no result showed."""
    return _not_delivered("No result of this conversation showed this window number, and a window number comes from a "
                          "look at that window (input_visible_controls, «window N») or from app_open («window»). "
                          "Look for the window it is for first and pass the number that look shows; if no look "
                          "shows it, it is not open: say so, and type or press nothing in another window",
                          window=window)


# I13 (R5-2, R5-3): when a failed lookup listed the window in front, or the mind told it (ask_front), «no result
# showed that window» denies what the model read: it says no call found it. Only then: with that wording everywhere the
# model read it as no window open and gave up on the window in front it was asked for (I13 bench, unforced, held-out of
# another hand: «dale enter» 8/8 → 3/8, i7 C-KP 12/15 → 9/15, «No lo presioné: no había ninguna ventana abierta»); after
# ask_front, where the model knows it is open, the window in front wanted stayed 36/39 → 36/39.
def front_unseen_not_run(front: str, mentioned: bool = False) -> str:
    """The result of a typing or a key with no window held by «unopened_app»: the window in front it would have reached.
    ``mentioned``: a result that did not show it (a failed lookup's list, the mind's ask_front) named it."""
    seen = ("no call of this conversation found that window or opened it" if mentioned
            else "no result of this conversation showed that window")
    return _not_delivered(f"With no window it would have gone to the window in front, and {seen}. If it is for that "
                          "window, make the call again as it was: this time it runs. If the person's words name another "
                          "application or window, it is not this one: look at that one (input_visible_controls with "
                          "its name) and pass the window "
                          "number that look shows; if no look shows it, it is not open: say so, and type or press "
                          "nothing in this one", windowInFront=front)


# Aid «said_file_name», I7 (AMD A2, 06-11, L6-ES2: 3 of 3): «crea un archivo llamado nota.txt en la carpeta …\no-existe»
# became file_write to «…\no-existe.txt», a name nobody said, and the reply told it as the file asked for. Only the form is
# compared, as «unopened_app» compares a window: the person's words name a file (a name with an extension) and the path
# writes another of that same extension that neither those words nor any result of the conversation show. Nothing is
# written; once per turn, so the model's next write runs as it is.
_FILE_NAME = re.compile(r"[^\s\\/:*?\"<>|«»“”‘’'`,;()\[\]]+\.([A-Za-z0-9]{1,5})(?!\w)")
FILE_UNSAID_REFUSED = "no se ejecutó: la ruta escribía un archivo que nadie nombró, y la persona nombró otro"


def file_unsaid_not_run(said: list[str], written: str) -> str:
    """The result of a file_write held by «said_file_name»: the names said and the one the path wrote."""
    return json.dumps({"status": "not_run", "reason": "the person's words name the file "
                                                      + " and ".join(f"«{name}»" for name in said)
                                                      + f", and this path writes «{written}», a name neither they nor "
                                                        "any result said: nothing was written. Write the path with the "
                                                        "file they named, keeping every folder they named",
                       "said": said, "written": written}, ensure_ascii=False)


# Aid «said_destination», FILEN159 (HELD7 E07, pre-w10: «cámbiale el nombre a borrador_carta.txt» became
# filesystem.sandbox.move.named {sourceFileName: borrador_carta.txt, destinationRelativePath: carta.txt} 2 of 3 and 2 of
# 10, a name nobody said, with no question; «said_file_name» watches only file_write). Only the form is compared, as
# «said_file_name» compares the file a write names and «said_setting» a setting: the destination's file name (the last
# part of destinationRelativePath), when it is not the source's own, is in the person's words of the conversation or in
# BAXY's own they heard (a name it offered and they took): whole, as its root without the extension, or as each word of
# three letters or more of that root being a word of theirs (a limit: shorter ones are left out, so «version 7»
# goes on for «version two»). A last part with no extension is taken as a folder (RVP17A D1) and
# goes on: the core keeps the file's name only with «path» and a folder that exists (InFolder); otherwise it renames
# the file to that name without extension or, with no «path» and a folder that exists, refuses (RVW17A N1, a limit
# written in LIMITES). A word inside another name they said is not theirs alone
# («carta» of «borrador_carta.txt»); a result's words do not count (a search lists names nobody chose). Nothing is moved
# and the model reads it as data; the move written again in that turn goes on as written (they may have said the name in
# a form this cannot match). A copy (copy: true) leaves the source as it was and is not this aid's.
DESTINATION_UNSAID_REFUSED = "no se ejecutó: le ponía al archivo un nombre que nadie dijo"
_NAME_ROOT = re.compile(r"\.[^\W_]{1,5}$")


def _name_words(name: str) -> list[str]:
    return re.findall(r"[^\W_]+", _fold(name))


def says_file_name(name: str, text: str) -> bool:
    """Aid «said_destination»: whether ``text`` says the file name ``name``: as one of its words (spaces, underscores or
    hyphens alike), as its root without the extension, or each word of three letters or more of that root (every word,
    if none has three) as a word of the text by itself; a word inside a longer name of the text does not count."""
    units: set[str] = set()
    for unit in re.split(r"[\s\\/]+", _fold(text)):
        unit = re.sub(r"^\W+|\W+$", "", unit)
        if unit:
            units.update({" ".join(_name_words(unit)), " ".join(_name_words(_NAME_ROOT.sub("", unit)))})
    units.discard("")
    leaf = _fold(name).strip()
    root = _NAME_ROOT.sub("", leaf)
    if {" ".join(_name_words(leaf)), " ".join(_name_words(root))} & units:
        return True
    words = _name_words(root)
    words = [word for word in words if len(word) >= 3] or words
    return bool(words) and all(word in units for word in words)


def destination_unsaid_not_run(source: str, destination: str, name: str, words: str) -> str:
    """The result of a move held by «said_destination»: the name nobody said and the person's words, as said. The fact
    of form only, as setting_unsaid_not_run's: it says nothing of what they meant."""
    # FILEN159B (banco, E07 on w10 + this aid, seeds 0-1, 9285): with «call it again exactly as before and it moves» in
    # «next», as said_setting's, the 4B called the same move again 4 of 4 and it went on; asked to ask, it asked «¿Cómo
    # quieres que se llame el archivo?» 2 of 2 and renamed to the name the person gave next. The move written again
    # still goes on (once a turn). FILEN159C (E07 on w10, same queue, seeds 0-4): a «next» that also asked to write the
    # move again when their words gave the name in another form brought a new unasked effect (s1: the letter rewritten
    # and an empty carta_final.txt) and nothing to gain (on 8 new cases of a folder alone or a name said in another
    # form the 4B never reached this move held, 0 of 60); it stays as it is.
    return json.dumps({"status": "not_run", "error": "name_not_said", "sourceFileName": source,
                       "destinationRelativePath": destination, "name": name,
                       "reason": f"nothing was moved yet and nothing failed: the name «{name}» is not among their "
                                 "words",
                       "theirWords": words,
                       "next": "ask them what name it gets, and move or rename nothing until they say it. Do not tell "
                               "them about this call"}, ensure_ascii=False)


# Aid «said_place», CLI1 (LEG3 on c2a4c76ac, 10-11: 17 of 48 weather requests with no place said became weather_current
# {location: "Santiago"}, the one city of the description's examples, and the reply gave Santiago's weather as the
# person's own). Only the form is compared, as «said_file_name» compares a file name: the location's name (before its
# first comma) has no word in the person's words of the whole conversation nor in any result, not even one alike in
# spelling (an erratum, «London» for «Londres»). Words in another alphabet cannot be compared by form: then it runs. Nothing
# is read; once per turn, so the model's next call runs as it is (the person may have named the place in words this
# cannot match). Without location the adapter reads where this PC is, approximately, and its result says so.
PLACE_UNSAID_REFUSED = "no se ejecutó: el clima pedía un lugar que nadie dijo"


def place_unsaid_not_run(wire: str, location: str) -> str:
    """The result of a weather call held by «said_place»: the place nobody said and the call that reads here."""
    return json.dumps({"status": "not_run", "reason": f"the person did not say «{location}», nor did any result of this "
                                                      "conversation: nothing was read. Without location, "
                                                      f"{wire} reads where this PC is, approximately: call {wire} {{}} "
                                                      "and say which place the weather is of. If the person did name "
                                                      "this place, the same call again reads it",
                       "location": location}, ensure_ascii=False)


# Aid «said_app», INT36A (gate H2, 13-11: «Abre WordPad y escribe: …» became app_open {appId: "Notepad"} 12 of 20 in
# Esencial on r4a and 20 of 20 with ing5-voz joined, the 1.5.2 0 of 20: the list of installed applications in app_open's
# description holds «Notepad» and no «WordPad», the description said «use one of these names as appId», and which of
# the two names the model writes is a near-tie that any text of the prefix moves; another application opened and was
# typed into, in silence). A sentence in the description on a name outside the list left 10 of 20 in Esencial and 14
# of 20 in Completo and moved other rows (INT36B took it out again), so the form is compared, as «said_place» compares a place: the
# appId is a whole name of that list and has no word in the person's words of the whole conversation, in BAXY's own
# (an offer they took) nor in any result, not even one alike in spelling. Nothing is opened; once per turn, so the same
# call again runs as it is (the person may have named it in words this cannot match: «el Bloc de notas» for
# «Notepad»), and a name outside the list runs too: its result says whether it is installed (APPB18: not one that
# app_aliases gives an installed name of the list, which the core opens as that one, «Notepad» as the Bloc de notas: it is
# judged by its words and by that name's, Mind._unsaid_app). With both, 0 of 20 in
# each profile; the result's first wording («decide again») made Completo type without opening, 4 of 10, on «abre el
# Bloc de notas y escribe…»: it now says that the same call again opens (0 of 10).
APP_UNSAID_REFUSED = "no se ejecutó: abría una aplicación que nadie nombró"


def app_unsaid_not_run(wire: str, app: str, words: str, asks: bool = False) -> str:
    """The result of an app_open held by «said_app»: the name nobody said and the person's words, as said. APPB18 (banco,
    the same tanda: with ««X» is a name of the installed list that is not in the person's words…» the model told them a
    reason nobody gave, «No abrí nada porque «Correo» no es el nombre exacto de la aplicación en el catálogo», 2 of 45
    where the base had 0; with «their words do not name «X»», 0). The fact of form only (2.ª revisión: «do not name» is
    false when they named it by another name this cannot match, «abre notepad» for «Bloc de notas»). FIX19C (RVW19C):
    «asks», a call with what it would search in the application (placeValue) in Normal: made again it is held by the App
    for the person's «sí» (app_not_named), so the next does not say it opens with no card."""
    again = (f"call {wire} again exactly as before: with what it would search in it, BAXY asks them first" if asks
             else f"call {wire} again exactly as before and «{app}» opens (CONF1: there is no card)")
    return json.dumps({"status": "not_run", "error": "application_not_named", "appId": app,
                       "reason": f"nothing was opened yet and nothing failed: «{app}» is not among their words",
                       "theirWords": words,
                       "next": f"if «{app}» is the application their words name, in their language or by another "
                               f"name of it, {again}. If their words name a different application, "
                               f"call {wire} with the name they said as appId: its result says whether it is installed. "
                               "Do not tell them about this call"}, ensure_ascii=False)


# Aid «said_setting», SET159 (HELD6 familia C, 1.5.7 = d3 ×3: «pon el tema oscuro en tu ventana», a setting BAXY does not
# have, became baxy_settings_set accessible_mode on and «lo puse para que sea menos cansado», 3 of 3; the core takes any
# pair of its domain, OwnSettingDomain): as «said_app» compares an application, the form is compared: none of the
# setting's names (setting_names.v1.json, derived by scripts/setting_names.py from the system's data, LEYSET1B: its rows
# in Ajustes as OwnBrakes.cs gives them, its id, the tool's description's examples whose setting they name, whole, and
# the words of four letters or more that description says it by in its parentheses and for no other setting, rare in
# the catalog (at most one in fifty other descriptions); no everyday word written by hand;
# in Bypass only, SET159's list, setting_names_sin_frenos.v1.json; for the language, the tool profile and the
# proposals, a name of the value too) is in the person's words of the
# conversation nor in BAXY's own they heard, not even alike in spelling
# (_alike). In Normal mode the call goes on marked «unnamed» and the App holds it for the person's «sí» (LEYSET1B); in
# Bypass nothing is changed and the model reads it as data; the same setting called again in that turn goes on as
# written (where it relaxes a brake, the App then asks the person's «sí», OwnBrakes). Limits of the form: a question or a
# complaint that names the setting is not this aid's to tell from a request (the model reads that); a name matched only
# alike (four first letters) or shared by sibling settings lets a call by; each setting is held once per turn.
SETTING_UNSAID_REFUSED = "no se ejecutó: cambiaba un ajuste que nadie nombró"


def _setting_names_data(file: str = "setting_names.v1.json") -> dict[str, Any]:
    try:
        data = json.loads((_DATA / file).read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError):
        return {}
    return data if isinstance(data, dict) else {}


SETTING_NAMES = _setting_names_data()
# LEYSET1B: in Bypass only, SET159's list as it was (everyday words written by hand): with no «sí» there, a setting held
# with the data's names alone and given back made the 4B say false things (banco LEYSET1B, B1). A debt of the law, declared
# in INFORME_LEYSET1B for APLAZADOS.
SETTING_NAMES_BYPASS = _setting_names_data("setting_names_sin_frenos.v1.json")


def setting_names(setting: str, value: str = "", bypass: bool = False) -> list[str]:
    """Aid «said_setting»: the names a setting of BAXY's own goes by, in Spanish and in English, and those of its value
    when the value is a name of its own (a language, a tool profile, a span of silence); empty for one it does not know.
    In Bypass, those of SET159's list (SETTING_NAMES_BYPASS)."""
    data = SETTING_NAMES_BYPASS if bypass else SETTING_NAMES
    entry = (data.get("settings") or {}).get(setting) or {}
    names = [str(name) for side in ("es", "en") for name in entry.get(side) or []]
    if names and setting in ("language", "tool_profile", "proposals"):
        names += [str(name) for name in (data.get("values") or {}).get(value) or []]
    return names


def says_a_setting(names: Sequence[str], text: str) -> bool:
    """Aid «said_setting»: whether ``text`` holds one of ``names`` whole: each of its words of three letters or more alike
    one of the text's words in spelling («wether» is «weather»)."""
    seen = set(_words(text).split())
    for name in names:
        words = [word for word in _words(name).split() if len(word) >= 3]
        if words and all(any(_alike(word, other) for other in seen) for word in words):
            return True
    return False


def setting_unsaid_not_run(wire: str, setting: str, value: str, words: str, bypass: bool = False) -> str:
    """The result of a baxy_settings_set held by «said_setting»: the setting and its names nobody said, and the person's
    words, as said. The fact of form only, as app_unsaid_not_run's: it says nothing of what they meant."""
    # SET159 (banco, 5 semillas): held, a setting the person had asked for by what it is was left as it was, whatever
    # the result said: «the setting «Overlay» is not among their words» → «No, ese no es el overlay» (H02 0 of 5, the
    # base 5 of 5); «their words do not name …» with what the setting does beside it → H02 0 of 5 with «te lo quito»
    # unsaid, and «letras más grandes y más contraste» 1 of 5 (the first wording 5 of 5). So the names hold the words
    # the tool's description says each setting by and such a request is not held; the first wording stays (C07 «tema
    # oscuro» 1 of 5 changed against 5 of 5). LEYSET1B: this result is Bypass's only (in Normal the App asks the person),
    # with the names of SETTING_NAMES_BYPASS, SET159's list.
    entry = ((SETTING_NAMES_BYPASS if bypass else SETTING_NAMES).get("settings") or {}).get(setting) or {}
    shown = [str(name) for side in ("es", "en") for name in (entry.get(side) or [])[:1]] or [setting]
    called = " / ".join(f"«{name}»" for name in dict.fromkeys(shown))
    return json.dumps({"status": "not_run", "error": "setting_not_named", "setting": setting, "value": value,
                       "reason": f"nothing was changed yet and nothing failed: the setting {called} is not among "
                                 "their words",
                       "theirWords": words,
                       "next": f"if their words ask to change this setting, by another name of it or by what it does, "
                               f"call {wire} again exactly as before and it changes. If what they asked for is not "
                               "this setting, change nothing else in its place and answer them. Do not tell them "
                               "about this call"}, ensure_ascii=False)


# Aid «said_app_whole», APP8 (VIVO12 fila 16: «abre Paint 3D» → app_open Paint without asking 4 of 4 live, «abre Super Lupa» →
# Lupa and «Lupa ya está abierta»; INFORME_APP7: 19 of 20 and 20 of 20 on the bench, as a first sentence, with the base
# the same as the candidates). «said_app» lets a call pass when its appId shares a word with what was said, and «Paint» is
# a word of «Paint 3D»; the first call is the model's, before any receipt, and nothing else says «3D» is missing. The name
# the person said is compared whole with the name of the application about to open, as a form: the model writes the
# name apart (a slot, as DIAX16 asks the application to close), and when that name holds every word of the installed
# name and has words that one has not, the call is held and goes back as data (installed, said, in the list or not) for
# the model to ask. Nothing is opened; no list of applications and none of words; once per turn, so the same call
# again runs; only when the turn's own words hold the whole installed name (a «sí» to an offer does not ask).
APP_LONGER_REFUSED = "no se ejecutó: el nombre que dijo la persona tiene palabras que el de la aplicación no tiene"
APP_NAME_SYSTEM = ("Lees lo que una persona le pidió a un asistente de voz de Windows. Contesta sólo con el nombre de la "
                   "aplicación que pide abrir, tal como lo dijo, completo y sin otras palabras.")
APP_NAME_NOTE = ("La persona dijo: «{said}»\n¿Qué aplicación pide abrir? Escribe su nombre completo tal como lo dijo, sin "
                 "artículos, verbos ni otras palabras de la frase.")


def app_longer_not_run(wire: str, app: str, said: str, extra: list[str], listed_as: str) -> str:
    """The result of an app_open held by «said_app_whole»: the installed name, the name said whole, the words the
    installed one has not, and whether the list of installed applications holds the name said."""
    held: dict[str, Any] = {"status": "not_run", "error": "application_name_longer", "appId": app, "saidName": said,
                            "extraWords": extra, "inInstalledList": bool(listed_as),
                            "reason": f"nothing was opened yet: «{app}» is installed, but the name the person said, "
                                      f"«{said}», has words its name has not"}
    if listed_as:
        held["installedAs"] = listed_as
        named = "is the name they said" if _words(listed_as) == _words(said) else f"«{said}» holds one of its names"
        held["next"] = (f"«{listed_as}» is installed and {named}: call {wire} with it as appId. Do not "
                        "tell them about this call")
    else:
        held["next"] = (f"the installed list has no application named «{said}»; whether «{app}» is the one they mean is "
                        "theirs to say: ask them in a short question, unless their words already name it. This call "
                        "opened nothing")
    return json.dumps(held, ensure_ascii=False)


# APP13 (VIVO16, fila 16: with app9 in, «abre Paint 3D» in Completo opened Paint 2 of 2: the gate said «ask», the question
# apart (save the slot's 49 k cells, ask, restore) spent the request's whole window of 24 s, TimeoutError, and a call whose
# question could not be read ran as before). A call the gate would have asked about, whose question gets no answer (it fails,
# or what it gives is empty or does not hold the installed name), is held all the same, and goes back as data: what the gate
# saw, and that the name they said could not be checked. Nothing is opened; once per turn, so the same call again runs.
APP_UNCHECKED_REFUSED = "no se ejecutó: no se pudo comprobar el nombre que dijo la persona"


def app_unchecked_not_run(wire: str, app: str, glued: list[str]) -> str:
    """The result of an app_open held by «said_app_whole» when the question apart that reads the name the person said
    got no answer: the installed name, the words of theirs the gate saw beside it that the name has not, and that the
    name said was not checked."""
    seen = (f"their words show it with {', '.join('«' + word + '»' for word in glued)} beside it, which that name has not"
            if glued else "their words do not show it as one piece")
    return json.dumps({"status": "not_run", "error": "application_name_unchecked", "appId": app,
                       "wordsNextToName": glued, "nameChecked": False,
                       "reason": f"nothing was opened yet: «{app}» is installed, but {seen}, and the name they said "
                                 "could not be checked",
                       "next": f"whether «{app}» is the one they mean is theirs to say: ask them in a short question, "
                               "unless their words already name it. This call opened nothing"}, ensure_ascii=False)


# Aid «said_store», DIAX6 (CASX1 H-051, H-053: a short search of a made-up title ending in «en Epic» →
# game_store_search 10 of 10 on the 1.5.5, which opens Steam's store; asking to open that title's page in Epic's app →
# game_store_page, Steam's page). The two
# store operations open the store of the launcher whose data name a game catalog (Steam); another launcher's store has
# its own places (app_places.v1.json, «store» and «places»), reached only by app_open. A «store» argument on the two
# operations did it (9 of 10 → 30 of 30) but moved a control: «ábreme la página de Ruta Polar en la tienda de Steam» went
# to a made-up store address in the browser 23 of 30 (39 of 40 on the 1.5.5), and the prefix with it. As «said_engine»:
# only the form is compared, a word of the person's words of this turn that is another launcher's «store» while theirs
# do not name the operations' own; the call is held once and goes back as data with the app_open of that launcher's
# place for the same words; the same call again runs as written. No prefix change. How the result is worded decided
# it (H-051 held, replayed 10 seeds): «call app_open … now: …; game_store_search opens steam's store, so call it again
# only if they want steam's» → game_store_search again 10 of 10; «app_open … is the call that searches epic's store, in
# its own launcher; game_store_search searches only steam's store. Call app_open now» → app_open 10 of 10, p 0.93.
STORE_SAID_REFUSED = "no se ejecutó: la persona nombró otra tienda"
STORE_PLACES = {"game.store.search": "results", "game.store.page": "game"}


def _store_launchers() -> tuple[str | None, dict[str, tuple[str, set[str]]]]:
    """The store the game store operations open (that of the launcher whose data name a game catalog) and every other
    launcher's: its store word → (its name, its places)."""
    try:
        data = json.loads((_DATA / "app_places.v1.json").read_bytes())
    except (OSError, json.JSONDecodeError):
        return None, {}
    apps = {name: body for name, body in (data.get("applications") or {}).items() if isinstance(body, dict)}
    own = next((body.get("store") for body in apps.values() if body.get("gameCatalog") and body.get("store")), None)
    return own, {body["store"]: (name, set(body.get("places") or {})) for name, body in apps.items()
                 if body.get("store") and body.get("store") != own}


OWN_STORE, OTHER_STORES = _store_launchers()


def store_said_not_run(wire: str, store: str, open_wire: str, arguments: dict[str, Any], search: bool) -> str:
    """The result of a game store call held by «said_store»: the store they named and the app_open of its place."""
    call = json.dumps(arguments, ensure_ascii=False, separators=(",", ":"))
    act = (f"searches {store}'s store", f"searches only {OWN_STORE}'s store") if search else (
        f"opens that game's page in {store}'s store", f"opens only {OWN_STORE}'s store")
    return json.dumps({"status": "not_run", "error": "store_named", "storeNamed": store,
                       "next": f"{open_wire} {call} is the call that {act[0]}, in its own launcher; {wire} {act[1]}. "
                               f"Call {open_wire} now"}, ensure_ascii=False)


# Aid «said_title», APPB14 (VIVOPC7 caso 43: «abre un documento de Word en blanco para dictar», with another document open,
# became office_document_create {title: "Nuevo documento", paragraphs: []} 3 of 3 on the PC with the stock model: a title
# nobody said written inside, the file saved in Documents\BAXY unasked, and 1 of 3 answers said it was blank). The tool
# always takes a title (its schema requires one), so with none said the model writes one. Only the form is compared, as
# a reminder's text is held to the person's words (routine_fill._theirs: every word of it theirs), a game's title to
# their words one after another (NetworkEgress.SaidInARow) and a click to a label with a word of theirs
# (says_a_word_of). A new document with no text is only its title, judged by its words of three letters or more (or with
# a digit): it is not theirs when one of them is no word of theirs in the conversation nor of BAXY's words just before
# their last ones; it is theirs, as it comes, when those words come one after another in one of their messages (or in
# BAXY's question). Measured on the base (9284, Completo): «…un documento de Word en blanco para dictar» became «Documento
# en blanco» 6 of 6, every word said, not in a row: then, only then, the model writes apart the title the person gave
# (TITLE_SAID_*, as APP_NAME_* writes the name of an application, APPB12; ~10 s in Completo on the PC, the slot saved and
# restored), and a judged word of the title that is no word of what was written apart (and of theirs) is not said;
# «NINGUNO» written, none of it is. A question that gets no answer holds nothing. A new document with text is theirs
# when its title or its text holds one of their words. A limit: a title of their words said one after another for
# something else («Documento de Word» for «…un documento de Word…») is theirs by form.
TITLE_SAID_SYSTEM = ("Lees lo que una persona le pidió a un asistente de voz de Windows. Contesta sólo con el título o el "
                     "nombre que la persona dio al documento, tal como lo dijo, o con NINGUNO si no dio ninguno.")
TITLE_SAID_NOTE = ("{asked}La persona dijo: «{said}»\n¿Qué título o nombre dio al documento? Escríbelo tal como lo dijo, "
                   "sin otras palabras de la frase; si no dio ningún título ni nombre, escribe NINGUNO.")
TITLE_SAID_ASKED = "BAXY había preguntado: «{asked}»\n"
TITLE_SAID_NONE = "ninguno"
# Whether a title whose judged words come one after another in what they said runs with no question apart (measured
# both ways in APPB14: with it, no seconds of more on a title said; without it, «Documento en blanco» said in a row is
# read apart too).
TITLE_IN_A_ROW = True
TITLE_UNSAID_REFUSED = "no se ejecutó: el documento nuevo llevaba un título que la persona no dijo"
DOCUMENT_UNSAID_REFUSED = "no se ejecutó: el documento nuevo no llevaba ninguna palabra de la persona"
DOCUMENT_OPS = ("office.document.create", "office_document_create")


def title_unsaid_not_run(wire: str, open_wire: str, title: str, unsaid: list[str], app: str | None,
                         gave: str | None = None) -> str:
    """The result of an office_document_create of no text held by «said_title»: the title and why it is not theirs (a
    word of it that is no word of theirs; or, ``gave``, the title read apart from their words, empty when they gave
    none), and the call that opens a blank document in the program with no title and nothing saved (``app``: the
    installed program; None when the list of installed applications does not hold it, and then none is offered)."""
    words = " and ".join(f"«{word}»" for word in unsaid)
    blank = json.dumps({"appId": app, "newDocument": True, "foreground": True}, ensure_ascii=False)
    why = (f"{words} {'is' if len(unsaid) == 1 else 'are'} not among the person's words" if gave is None
           else "the person's words give it no title" if not gave
           else f"the title the person's words give it is «{gave}», which has not {words}")
    return json.dumps({"status": "not_run", "error": "title_not_said", "title": title,
                       "reason": f"nothing was created and nothing is open: this call writes «{title}» as the title "
                                 f"inside a new document and saves it in Documents\\BAXY, and {why}",
                       "next": (f"{open_wire} {blank} is the call that opens a new blank document in {app}, with no "
                                "title and nothing saved: call it if that is what they asked; " if app else "")
                               + f"if they gave a title or a text, call {wire} with their words; if they asked for "
                               f"«{title}», call {wire} again exactly as before and it is created (CONF1: there is no card)"},
                      ensure_ascii=False)


def document_unsaid_not_run(wire: str, title: str) -> str:
    """The result of an office_document_create with text held by «said_title»: neither its title nor its text holds a
    word of the person's."""
    return json.dumps({"status": "not_run", "error": "document_not_said", "title": title,
                       "reason": f"nothing was created: neither the title «{title}» nor the text of this new document "
                                 "holds any of the person's words",
                       "next": f"write the title and the text with what they asked; if they asked for this, call {wire} "
                               "again exactly as before and it is created (CONF1: there is no card)"}, ensure_ascii=False)


# The same aid for app_close, INT36F (BAN2 b2p-41: «cierra la calculadora y el bloc de notas» became app_close {appId:
# "Command Prompt"} 6 of 10 on int36c, the 1.5.2 and int36b 0 of 10: a near-tie of the joined prefix; an application
# nobody named closed, its unsaved work with it, and the answer said the calculator was closed). Beside what was said
# and shown, the window in front when they spoke names what «ciérrala» or «cierra esto» means.
APP_UNCLOSED_REFUSED = "no se ejecutó: cerraba una aplicación que nadie nombró"
CLOSE_OPS = ("app.close", "app_close")
# INT36G (cn-18): with the result above, the 4B still did not repeat the call 9 of 10 («no lo nombraste exactamente
# así»): whether the held name is one the person named is asked of the model in a closed question of its own, apart from
# the conversation (as ALR9's RING_READ_*), on their words and that name; «yes» runs the call, «no» or unreadable holds it.
SAME_APP_SYSTEM = ("Lees lo que una persona le pidió a un asistente de voz de Windows y el nombre de una aplicación instalada. "
                   "Contesta con una palabra: yes o no.")
SAME_APP_NOTE = ("La persona dijo: «{said}»\nAplicación instalada: «{app}»\n¿Es «{app}» una de las aplicaciones que nombran "
                 "sus palabras, quizá con otro nombre o en otro idioma? yes = sí, es esa misma aplicación; no = es otra "
                 "aplicación, o no la nombran.")
SAME_APP_GRAMMAR = 'root ::= "yes" | "no"'


def app_unclosed_not_run(wire: str, app: str, words: str) -> str:
    """The result of an app_close held by «said_app»: the name nobody said and the person's words, as said."""
    return json.dumps({"status": "not_run", "error": "application_not_named", "appId": app,
                       "reason": f"nothing was closed yet: «{app}» is a name of the installed list that is not in the "
                                 "person's words, in any result of this conversation nor in the window in front",
                       "theirWords": words,
                       "next": f"if «{app}» is the application their words name, in their language or by another "
                               f"name of it, call {wire} again exactly as before: it closes. If their words name a "
                               f"different application, call {wire} with that one. Do not tell them about this call"},
                      ensure_ascii=False)


# Aid «close_one», CONS1 (VIVO33 caso 31, F2 2 de 2: «cierra la ventana administrator» → window_resolve of the console's program,
# which lists two windows, and app_close {appId: "powershell"}, whose card read «Cerrar app · powershell»: with a «sí» every
# console would close, the leader's among them; banco CONS1: 3 of 5 on the base). An app_close by the application's name
# after a window_resolve of this turn listed several windows of that very application closes all of them. Only the form is
# compared (the appId against the program of the windows a result of this turn listed): it goes back once, as data, with
# those windows by their own fields, for the model to close the one the person meant by its windowId, to ask which, or to
# call again for the whole application. The same when no window was resolved but their words say, whole, the title of an open
# window (the App's «named» list) of that program: they named a window, not the application. Nothing is closed; once per turn,
# so the same call again runs as written.
CLOSE_MANY_REFUSED = "no se ejecutó: cerraba todas las ventanas de una aplicación y había varias abiertas"


def close_many_not_run(wire: str, app: str, windows: list[dict[str, Any]]) -> str:
    """The result of an app_close held by «close_one»: the windows of the application the earlier result listed."""
    return json.dumps({"status": "not_run", "error": "application_has_several_windows", "appId": app,
                       "reason": f"nothing was closed yet: «{app}» has {len(windows)} windows open, in windows, and closing it "
                                 "by its name closes every one of them",
                       "windows": windows,
                       "next": f"if the person asked to close one window, call {wire} with the windowId of that one; if their "
                               f"words do not say which, ask them which; if they asked to close the application with all its "
                               f"windows, call {wire} again exactly as before. Do not tell them about this call"},
                      ensure_ascii=False)


def close_named_not_run(wire: str, resolve: str, app: str, windows: list[dict[str, Any]]) -> str:
    """The result of an app_close held by «close_one» when the person's words say the whole title of an open window of that
    application: the window they named, by its fields (its program and title as they said it)."""
    return json.dumps({"status": "not_run", "error": "application_has_the_window_named", "appId": app,
                       "reason": f"nothing was closed yet: their words name an open window of «{app}», in windows, and "
                                 "closing the application by its name closes every window it has, that one among them",
                       "windows": windows,
                       "next": f"their words name that window, not the application: call {resolve} with its program as "
                               f"applicationName to get its windowId and then {wire} with that windowId; if more than one "
                               "of that program's windows could be the one they said, ask them which. Do not tell them about "
                               "this call"},
                      ensure_ascii=False)


# Aid «said_process», DIAX5 (CASX1, Notion H-049: «se pegó, apágalo y préndelo» with Spotify in front became
# system_process_terminate_named {name: "chrome.exe"} 3 of 3 on the 1.5.5 and the 1.5.4, and «está pegado, reinícialo»
# with nothing in front 3 of 3: a program nobody named, killed with its unsaved work, unasked in Bypass, RiskPolicy). As
# «said_app» compares an app_close, the form is compared: the program (its executable name without «.exe») has no word
# in the person's words of the conversation, in BAXY's own nor in any result, not even alike in spelling or by another
# of its names (names_app), and the model, asked apart as INT36G asks it (SAME_APP_*), does not read it as one their
# words name («el navegador» for chrome.exe). Unlike a graceful close, the window in front does not name it: H-049's
# complaint was «cerró Spotify sin preguntar», Spotify in front; told chrome.exe was held with Spotify in front, the 4B
# killed Spotify 2 of 3 (DIAX5). Nothing is ended; the result says so with the window in front, to ask about, and in
# that turn it does not run while the form does not change: called again, it is held again and the model answers in
# words.
PROCESS_UNSAID_REFUSED = "no se ejecutó: cerraba a la fuerza un programa que nadie nombró"
TERMINATE_OPS = ("system.process.terminate.named", "system_process_terminate_named")


def process_unsaid_not_run(wire: str, program: str, words: str, front: str) -> str:
    """The result of a system_process_terminate_named held by «said_process»: the program nobody named, the person's
    words, as said, and the window in front when they spoke."""
    held = {"status": "not_run", "error": "program_not_named", "name": program,
            "reason": f"nothing was ended: «{program}» is not in the person's words, in BAXY's nor in any result of "
                      "this conversation",
            "theirWords": words}
    if front:
        held["windowInFront"] = front
    held["next"] = (f"if their words name another program, call {wire} with its executable name; else ask them in a "
                    f"short question which program they mean. In this turn a program nobody named, the one in front "
                    f"too, is not ended")
    return json.dumps(held, ensure_ascii=False)


PROCESS_UNSAID_AGAIN = json.dumps({"status": "not_run", "error": "program_not_named",
                                   "reason": "nothing was ended again: nobody named this program",
                                   "next": "answer only with a short question of which program they mean; say nothing "
                                           "of this call"})


# Aid «said_scope», DIAX16 (DIAX12's bench, 1.5.5 and diax5 alike, the 4B ×10: «Cierra Opera entero, que no quede nada
# abierto atrás» → window_close_all 2 of 10, every window of the desktop and the unsaved work of other applications;
# «Termina Steam, ya terminé de jugar» → game_install_cancel_active 10 of 10, «game» 0.57 against «app» 0.30 for its
# first token: a download in progress cancelled when the person asked to close a program). Both calls reach past what
# was named: all the windows of every application, or something running that nobody mentioned. As «power_on_again»
# does, before one runs the model is asked apart, in a closed question of its own on the person's words (and on BAXY's
# question and their turn before when BAXY had just asked), which of the two their words ask: the call's whole reach or
# closing one application; the second holds it with what the call does and the tool that closes one application, and in
# that turn it does not run again while the words do not change (as «said_process»: told once and allowed again, the 4B
# repeats the call, DIAX5). Asked to choose between two words (todas/una, descargas/cerrar, as DIAX5 asks apagar or
# reiniciar), the 4B read «ciérrame el Chrome del todo» and «con todas sus ventanas» as «todas» (held-out A01, A05 2 of 2
# with the call run) and no wording of eight did better on DIAX16's own phrases (w\sonda.py: 6-8 of 8 one application
# read right, and 2-6 of 6 the whole reach); asked to write the application they ask to close, or the call's word when
# they ask for its reach (as a slot is filled, not a judgement), 8 of 8 and 5 of 6 («cierra todas las ventanas menos
# Spotify» wrote Spotify: held, nothing runs), and 9 of 10 for the launcher and the downloads (w\sonda3.py, sonda4.py).
SCOPE_SYSTEM = ("Lees lo que una persona le pidió a un asistente de voz de Windows. Contesta sólo con el nombre de una "
                "aplicación o con la palabra {w}.")
SCOPE_NOTE = ("{before}La persona dijo: «{said}»\n¿Qué aplicación pide cerrar? Escribe su nombre. Si no pide cerrar una "
              "aplicación sino {what}, escribe {w}.")
SCOPE_NOTES = {
    "window.close.all": ("todas", "todo lo abierto en el escritorio"),
    "game.install.cancel.active": ("descargas", "cancelar o parar las descargas o instalaciones de juegos en curso"),
}
SCOPE_REACH = {"window.close.all": "closes every open window of the desktop, of every application",
               "game.install.cancel.active": "cancels the game downloads and installs in progress"}
SCOPE_UNSAID_REFUSED = "no se ejecutó: llegaba más allá de la aplicación que pedían cerrar"


def scope_unsaid_not_run(wire: str, reach: str, words: str) -> str:
    """The result of a call held by «said_scope»: what it would have done and the person's words, as said."""
    return json.dumps({"status": "not_run", "error": "scope_not_asked",
                       "reason": f"nothing ran: {wire} {reach}, and the person's words ask to close one application",
                       "theirWords": words,
                       "next": f"to close the application their words name, with all its windows, call app_close with "
                               f"its appId. In this turn {wire} does not run while their words ask to close one "
                               f"application; if you cannot tell what they want closed, ask them in a short question"},
                      ensure_ascii=False)


SCOPE_UNSAID_AGAIN = json.dumps({"status": "not_run", "error": "scope_not_asked",
                                 "reason": "nothing ran again: the person's words ask to close one application",
                                 "next": "close the application they named with app_close, or answer with a short "
                                         "question of what they want closed; say nothing of this call"})


# Aid «said_days», RUT16 (RUT15's owner phrase, «todos los lunes, miércoles y viernes a las 10 10 de la mañana digas
# Buenos días…», in Esencial: 7 of 10 a reminder at 10:10 with recurrence daily, 2 of 10 three reminders once each, on
# Saturday, Sunday and Monday at the time it was said). An alarm or reminder rings once, every day or every hour
# (WindowsScheduledNotificationAdapter), so a create is compared by form with the days of the week the person's words of
# the turn name, as routine_fill compares the days a routine reads (routine_guide's names of the days): recurrence daily
# with days named and «todos los días» unsaid, or once on a day none of them is (and no «hoy» or «mañana» said). Nothing
# is set; the result says so, as data, and the model decides again, once per turn (the same call then sets it).
RING_DAYS_REFUSED = "no se ejecutó: sonaba otros días que los dichos"
DAY_NAMES_EN = ("Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday")


def ring_days_not_run(named: Collection[int], due: _dt.datetime | None, today: _dt.date, routines: str,
                      twice: str, every_day: bool = False, hourly: bool = False, weekly: bool = True,
                      start: _dt.datetime | None = None) -> str:
    """The result of a schedule.alarms create held by «said_days»: the days said, the day it rang and the date each
    day said comes next (Test of Time, arXiv 2406.09170: date arithmetic is where models slip), what rings on some days
    of the week, and the number the ear may have written twice («10 10»). I174: for days said once (not `weekly`), only
    data of form: the days the words name, that the call rings every day and the first time it rings (`start`)."""
    days = sorted(named)
    said = ", ".join(DAY_NAMES_EN[day] for day in days[:-1]) + (" and " if len(days) > 1 else "") + DAY_NAMES_EN[days[-1]]
    if due is None:
        # I174 (A1 of RVL30): «do not say every day» is false for «alarma diaria», «por las mañanas» or «nightly»
        # (they are not in DAILY): where the call is held every time with days said once, only facts; where it is held
        # once, cand-157's own words (other wordings made the 4B rewrite the call and claim another start: _ring_days)
        reason = (f"the person's words name {said}" + (" and do not say every day" if weekly or not every_day else "")
                  + "; recurrence "
                  + ("hourly rings every hour of all seven days" if hourly else "daily rings on all seven days")
                  + " of the week"
                  + (f", first on {DAY_NAMES_EN[start.weekday()]} {start:%Y-%m-%d} at {start:%H:%M}"
                     if start is not None and not weekly and every_day else "")
                  + ": nothing was set")
    else:
        nexts = [today + _dt.timedelta(days=(day - today.weekday()) % 7 or 7) for day in days]
        reason = ((f"this rings once, on {DAY_NAMES_EN[due.weekday()]} {due:%Y-%m-%d} at {due:%H:%M} only, and the "
                   f"person's words name {said} as every week: nothing was set" if due.weekday() in named else
                   f"this rings once, on {DAY_NAMES_EN[due.weekday()]} {due:%Y-%m-%d} at {due:%H:%M}, a day the "
                   f"person's words do not name (they name {said}): nothing was set. "
                   + "; ".join(f"The next {DAY_NAMES_EN[after.weekday()]} is {after:%Y-%m-%d}" for after in nexts)))
    # I173: where the call is held only once (it rings once, or daily where the words say something comes back), the
    # sentence says again what an alarm rings, as in cand-157: without it (VIVA3), in ho-03 of I172 the 4B set a reminder
    # on each day named (2 of 5 seeds, cand-157 0); a call that rings every day or hour against those days is held by
    # form (every_day), so it no longer teaches a way out (A2 of RVL23).
    reason += (". An alarm or reminder " + ("never rings" if every_day else "rings once, every day or every hour, never")
               + " only on some days of the week; a text "
               "BAXY says at an hour on some days of every week is a routine" + (f" ({routines})" if routines else "")
               # VIVA2 (T13 of VIVO6): a call that rings every day is never what words that name some days every week
               # ask: the 4B read «the same call again sets it» and made it again, a daily alarm at the hour of the request.
               + ((f". This call rings every {'hour' if hourly else 'day'}, so it is not what they asked: the same call "
                   "again does not run" if weekly else
                   # I174 (A1 of RVL30): what they asked is theirs to say; the call's days are data
                   f". This call rings every {'hour' if hourly else 'day'}, also on days the person's words do not "
                   "name: the same call again does not run")
                  if every_day else ". If what they asked is what this call sets, the same call again sets it"))
    if twice:
        reason += (f". Their words have the number «{twice}» twice in a row: speech recognizers repeat a number by "
                   f"mistake, so it is «{twice}» said once, an hour with no minutes, unless the two clearly are an "
                   "hour and its minutes")
    # RUT1 (VIVF12: with other turns before it, the 4B read «is a routine» and asked its own «¿Quieres que configure
    # una rutina…?», taking it for one said by a word, or set a reminder once for each of the next Mondays): with days
    # of every week, `next` names the routines tool and what it does. Measured (banco, Completo, three turns before,
    # ×20, seeds 0-19 of the choice; INFORME_RUT1): guide opened in the turn of the order 9 of 20 → 13 of 20, routine
    # saved 9 → 16 of 20, samples with reminders once nobody asked for 9 of 20 (58 reminders) → 0 of 20. Other wordings
    # did worse: a field with only the tool, «a routine at a time (no word to say)…», the tools' descriptions.
    return json.dumps({"status": "not_run", "reason": reason, "days": [DAY_NAMES_EN[day] for day in days],
                       **({"next": f"{routines}: it asks the person what it needs, one question at a time, and saves "
                                   "nothing without their yes"} if weekly and routines else {})}, ensure_ascii=False)


def _days_listed(days: list[int]) -> str:
    return ", ".join(DAY_NAMES_EN[day] for day in days[:-1]) + (" and " if len(days) > 1 else "") + DAY_NAMES_EN[days[-1]]


def ring_undated_not_run(named: Collection[int], due: _dt.datetime, today: _dt.date) -> str:
    """ALAR3 (R1 of VIVO8): the result of a schedule.alarms create once that writes no date, held by «said_days» when
    the person's words name two or more days once: the day its clock comes next, and the date each day said comes next
    (as ring_days_not_run). Only data of form: which day they meant is theirs to say. ALAR4 (revisión de ALAR3,
    hallazgo 2): the cause is the date missing, not the days being different («…different days: nothing was set» was
    said back as «no se pudo porque pediste dos días distintos», R1 s7)."""
    days = sorted(named)
    nexts = [today + _dt.timedelta(days=(day - today.weekday()) % 7 or 7) for day in days]
    reason = (f"nothing was set: this call has no date in at, so it would ring the next time {due:%H:%M} comes, "
              f"{DAY_NAMES_EN[due.weekday()]} {due:%Y-%m-%d}. The person's words name {_days_listed(days)}; a call with "
              "no date does not say which of those days it is for. "
              + "; ".join(f"The next {DAY_NAMES_EN[after.weekday()]} is {after:%Y-%m-%d}" for after in nexts)
              + ". A call whose at has the date (YYYY-MM-DDTHH:MM) rings on that date")
    return json.dumps({"status": "not_run", "reason": reason, "days": [DAY_NAMES_EN[day] for day in days]},
                      ensure_ascii=False)


def ring_undated_again(named: Collection[int]) -> str:
    """ALAR3: the result of another call that writes no date after ring_undated_not_run or ring_days_not_run, with two
    or more days said once: it does not run (the turn's calls end, as _close_repeat does)."""
    days = sorted(named)
    return json.dumps({"status": "not_run", "error": "ring_day_not_written", "days": [DAY_NAMES_EN[day] for day in days],
                       "reason": f"nothing was set again: this call has no date in at; the person's words name "
                                 f"{_days_listed(days)}",
                       "next": "answer with a short question of which day it should ring, or say that no alarm was set"},
                      ensure_ascii=False)


def ring_start_not_run(named: Collection[int], first: _dt.datetime, today: _dt.date) -> str:
    """ALAR5 (E11/E16 of VIVOE2, R4/R7 of VIVO8): the result of a daily schedule.alarms create held when the person's
    words name one day of the week once, tied by its form to a start or an end (routine_fill._tied_days, FIX168),
    and the call's first ring is on another day («a partir del lunes» said on
    Saturday: `at` 2026-11-24, or «07:00», which rings on Sunday). Only data of form: the day and date it first rings, the
    day they name and the date it next comes (the 4B counts the date of a weekday from another weekday wrong; Test of
    Time, arXiv 2406.09170). ALAR6 (B1 of RVAL5): the same call again does not run (ring_start_again), only a call that
    rings first on the day said does, and the text says exactly that: it promised «the same call again sets it»."""
    day = min(named)
    after = today + _dt.timedelta(days=(day - today.weekday()) % 7 or 7)
    reason = (f"nothing was set: this call rings every day, first on {DAY_NAMES_EN[first.weekday()]} {first:%Y-%m-%d} at "
              f"{first:%H:%M}. The person's words name {DAY_NAMES_EN[day]}. The next {DAY_NAMES_EN[day]} is "
              f"{after:%Y-%m-%d}. A call whose at has the date (YYYY-MM-DDTHH:MM) rings first on that date. The same call "
              f"again does not run; a call that rings first on {DAY_NAMES_EN[day]} does")
    return json.dumps({"status": "not_run", "reason": reason, "days": [DAY_NAMES_EN[day]]}, ensure_ascii=False)


def ring_start_again(named: Collection[int], first: _dt.datetime, today: _dt.date) -> str:
    """ALAR5: the result of another daily call that first rings on a day the person's words do not name, after
    ring_start_not_run (it does not run: the turn's calls end, as _close_repeat does). The 4B wrote again the date it
    had written («at» 2026-11-24 for a Thursday, 3 of 10 in Esencial) and said the day asked: only data, and what the
    answer may be, as ring_undated_again says it."""
    day = min(named)
    after = today + _dt.timedelta(days=(day - today.weekday()) % 7 or 7)
    return json.dumps({"status": "not_run", "error": "ring_start_not_asked", "days": [DAY_NAMES_EN[day]],
                       "reason": f"nothing ran again: this call rings every day, first on {DAY_NAMES_EN[first.weekday()]} "
                                 f"{first:%Y-%m-%d} at {first:%H:%M}; the person's words name {DAY_NAMES_EN[day]}, the next "
                                 f"{DAY_NAMES_EN[day]} is {after:%Y-%m-%d}",
                       "next": "answer with a short question of when it should start, or say that no alarm was set"},
                      ensure_ascii=False)


def ring_days_again(named: Collection[int], routines: str, weekly: bool = True) -> str:
    """VIVA2: the result of the same kind of call again, once «said_days» held a daily alarm on days said as every week:
    it does not run, and says what the words ask (a routine) with the days as data (the turn's calls end, as
    _close_repeat does). I173: for days said once («el jueves»), it says only that and the days, with no routine. I174
    (A1 of RVL30): with no claim on what the person meant («once, with nothing that comes back» was false for «alarma
    diaria a partir del lunes»): only that the call rings on days their words do not name, and the days they name."""
    days = sorted(named)
    if not weekly:
        said = ", ".join(DAY_NAMES_EN[day] for day in days[:-1]) + (" and " if len(days) > 1 else "") + DAY_NAMES_EN[days[-1]]
        return json.dumps({"status": "not_run", "error": "ring_days_not_asked", "days": [DAY_NAMES_EN[day] for day in days],
                           "reason": f"nothing ran again: this call rings again and again, also on days the person's "
                                     f"words do not name (they name {said})",
                           "next": "answer with a short question of when it should ring, or say that no alarm was set"},
                          ensure_ascii=False)
    return json.dumps({"status": "not_run", "error": "ring_days_not_asked", "days": [DAY_NAMES_EN[day] for day in days],
                       "reason": "nothing ran again: an alarm or reminder never rings only on some days of the week, and "
                                 "the person's words name some days of the week",
                       "next": "a text BAXY says at an hour on some days of every week is a routine"
                               + (f" ({routines})" if routines else "")
                               + "; answer with a short question of what it should say, or say that no alarm was set"},
                      ensure_ascii=False)


# VIVA2 (T13 of VIVO6, 19-11: «recuérdame todos los lunes a las 10 de la mañana que revise las facturas» → a daily
# reminder with inMinutes 1440 rung at 19:55, the hour of the request) added two holds: «said_days» (above: a daily or
# hourly call when days of the week were said; it is what holds T13's chain) and «said_ring_hour» (a call whose hour
# is none of the clock times the words say). I170 and I171 narrowed the second to a call that rings at the time of
# day of the request; I172 (A1 of RVL28) measured it with the clock at the request: when the reminder asked is itself
# at that time («mañana por la tarde» said at 17:00 «que el lunes a las 10…»), the right call was held and the 4B then
# set it at the event's hour (27 of 35 with the call fixed, with or without hours in the result; cand-157, with no
# such hold, 0 of 35). Its only gain was a one-off call at the hour of the request for «mañana a las 10», which
# nothing measured as a real failure. It is gone: what is left is the model's decision, as in cand-157.


# Aid «said_routine», RUT18 (VIVO23 row 3 and CAL1, a new conversation with a routine at 10:00: «cambia la de las 10:00 a
# las 11» became calendar.event.list 10 of 10 in Completo, in the 1.5.3 and the 1.5.4, opening Outlook for 70-157 s, and
# the routine stayed as it was; in Esencial «Borra la de las 10:00.» cancelled no alarm and the 4B asked «¿la desactive o
# la borre?» naming none): the model's first decision has nothing of the routines kept (Mind.routines only).
# RUT19 (REVX1 R-1, R-2, R-3): held before it ran, the call was held whatever it asked («Ponme una alarma a las 10:00.»,
# «¿Qué tengo mañana a las 10:00 en el calendario?», a cancel while that alarm rang) and the result said «the person's
# words name a routine», which is not known; with an event at 10:00, «Cambia la reunión de las 10:00 a las 11.» went to
# the routine and the meeting stayed (h31, 3 of 3; the 1.5.4 moved it). Now nothing is held: the call runs, and only
# when its own result found nothing there (a calendar read with no event starting at that clock; a cancel with no alarm
# or reminder at it) is the routine that is there said beside it, as what is known: the clock they wrote (H:MM) is that
# routine's, or two words of four letters or more of what it says are in theirs (a routine with fewer has no words to
# match). The model decides. Sources: SGD schema-guided dialogue (Rastogi et al., AAAI 2020, arXiv 1909.05855): the
# system state is the services' results, not a guess of the user's intent; ReAct (Yao et al., ICLR 2023, arXiv
# 2210.03629): the observation of the action taken is what the next decision reads.
ROUTINE_SAID_TEXT_WORDS = 2
ROUTINE_SAID_LETTERS = 4
EVENT_CLOCK = re.compile(r"(\d{1,2}):(\d{2})")
ROUTINE_NOTHING_CALENDAR = "; en lo que leyó del calendario no hay nada que empiece a las {clock}"
ROUTINE_THERE_CLOCK = "; la hora que escribió la persona, {clock}, es la de su rutina «{name}»: {item}"
ROUTINE_THERE_WORDS = "; {words}, que escribió la persona, están en lo que dice su rutina «{name}»: {item}"
ROUTINE_THERE_TOOL = "; {tool} cambia, desactiva y borra una rutina, y antes se lo pregunta a la persona diciéndole cuál"


def _alike(word: str, other: str) -> bool:
    """Whether two folded words are one name: equal, or of four letters or more and alike in spelling."""
    return word == other or (min(len(word), len(other)) >= 4 and (
        word[:4] == other[:4] or difflib.SequenceMatcher(None, word, other).ratio() >= 0.75))


def _name_glued_words(app: str, words: str, reach: bool = False) -> list[str] | None:
    """APP9, the cheap gate of aid «said_app_whole»: None when the words of the turn show the name of the application as
    the installed one (no question); otherwise the words they show glued to it that the name has not (the one just
    before or just after it in the same clause; empty when they do not show it in one piece). A form of the words, not what they mean: what the person said as the installed name,
    with the verb before it, goes by without the question. The word that opens a clause is not counted before the name
    (it is where the verb goes); a glued word is one with a digit, one joined with no space («Paint.NET»), one of four
    letters or more (three if it closes the clause), or a capitalised one (unless every word of the clause is). Deciding what they asked is the
    question's: this only decides whether it is worth its seconds. APPB12, <reach> (the installed name said only in
    part): past a small word of three letters or fewer, the word beyond it on either side counts as glued when it has
    four letters or more («bloc» in «el bloc de notas» for «Notas rápidas»), but not a clause's first word."""
    wanted = _words(app).split()
    if not wanted:
        return None
    found = False
    glued: list[str] = []
    for clause in re.split(r"[,;:!?¿¡…]+|\.(?=\s|$)", words):
        tokens = [(m.group(), _fold(m.group()), m.start(), m.end()) for m in re.finditer(r"[^\W_]+", clause)]
        shown = [t[1] for t in tokens]
        titled = len(tokens) > 1 and all(t[0][0].isupper() for t in tokens)
        for start in range(len(tokens) - len(wanted) + 1):
            if not all(_alike(wanted[k], shown[start + k]) for k in range(len(wanted))):
                continue
            found = True
            end = start + len(wanted)
            for index, side in ((start - 1, "before"), (end, "after"), (end + 1, "after2"), (start - 2, "before2")):
                if index < 0 or index >= len(tokens) or (side in ("before", "before2") and index == 0):
                    continue
                text, _, begins, ends = tokens[index]
                if side == "before2" or (reach and side == "after2"):
                    small = tokens[index + 1 if side == "before2" else end][0]
                    if reach and sum(ch.isalpha() for ch in small) <= 3 and sum(ch.isalpha() for ch in text) >= 4:
                        glued.append(text)
                        continue
                    if side == "before2":
                        continue
                touching = (ends == tokens[start][2]) if side == "before" else (
                    begins == tokens[end - 1][3] if side == "after" else False)
                letters = sum(ch.isalpha() for ch in text)
                capital = text[0].isupper() and not titled and not clause.strip().isupper()
                if side == "after2":  # «Skype for Business»: past a small word, a capitalised one or one with a digit
                    if capital or any(ch.isdigit() for ch in text):
                        glued.append(text)
                    continue
                if (touching or any(ch.isdigit() for ch in text) or letters >= 4
                        or (side == "after" and index == len(tokens) - 1 and letters >= 3) or capital):
                    glued.append(text)
    if glued:
        return list(dict.fromkeys(glued))
    return None if found else []


def _latin_only(text: str) -> bool:
    return all(not ch.isalpha() or "LATIN" in unicodedata.name(ch, "") for ch in text)


# What the model reads at the end of the last result of a turn that takes no more calls.
NO_MORE_CALLS = ("\n[Este turno no admite más herramientas: responde ahora a la persona sólo con lo que muestran los "
                 "resultados.]")


def _flips(before: Any, now: Any) -> bool:
    """Whether ``now`` is ``before`` with only yes/no values turned the other way (the same keys, the rest equal)."""
    if not isinstance(before, dict) or not isinstance(now, dict) or before.keys() != now.keys():
        return False
    turned = [k for k in now if isinstance(now[k], bool) and isinstance(before[k], bool) and now[k] != before[k]]
    return bool(turned) and all(now[k] == before[k] for k in now if k not in turned)


def _call_key(arguments: Any) -> str:
    """A call's arguments as one text, so the same arguments written in another order or with a key left out as null
    are the same call."""
    if isinstance(arguments, str):
        try:
            arguments = json.loads(arguments)
        except json.JSONDecodeError:
            return arguments
    if isinstance(arguments, dict):
        arguments = {k: v for k, v in arguments.items() if v is not None}
    return json.dumps(arguments, sort_keys=True, ensure_ascii=False)


def _same_ended(receipt: dict[str, Any], wire: str, arguments: Any, *outcomes: str) -> bool:
    """Whether ``receipt`` is a call of ``wire`` with these arguments that acted and ended in one of ``outcomes``."""
    return (receipt.get("tool") == wire and not receipt.get("read")
            and str(receipt.get("outcome") or "").startswith(outcomes)
            and _call_key(receipt.get("arguments") or {}) == _call_key(arguments))


def _loaded(observation: Any) -> Any:
    """A result as the data it is, or its text when it is not JSON."""
    if not isinstance(observation, str):
        return observation
    try:
        data = json.loads(observation)
    except json.JSONDecodeError:
        data = observation
    return data


def _repeat_adds(declared: Any, arguments: Any) -> bool | None:
    """Whether making this call again adds another effect, as the catalog says it (catalog.configure «addsOnRepeat»:
    true, false, or the conditions on the arguments of which one must hold, ProductCatalog's OperationRepeat); None:
    the catalog did not say."""
    if isinstance(declared, bool):
        return declared
    if not isinstance(declared, list):
        return None
    given = arguments if isinstance(arguments, dict) else {}

    def text(value: Any) -> str | None:  # as EffectCondition reads it: a string with something in it, as written
        return value if isinstance(value, str) and value.strip() else None

    def holds(condition: Any) -> bool:
        if not isinstance(condition, dict):
            return False
        value = given.get(str(condition.get("argument") or ""))
        if "is" in condition:
            return text(value) is not None and text(value).lower() == str(condition["is"]).lower()
        if condition.get("isTrue"):
            return value is True
        if condition.get("named"):
            return text(value) is not None
        return bool(condition.get("unnamed")) and not text(value)

    return any(holds(condition) for condition in declared)


def _same_done(turn: dict[str, Any], wire: str, arguments: Any, *outcomes: str) -> dict[str, Any] | None:
    """The turn's first call of ``wire`` with these arguments that acted and ended in one of ``outcomes``, or None."""
    return next((r for r in turn.get("receipts") or [] if _same_ended(r, wire, arguments, *outcomes)), None)


def same_call_places(application: str | None) -> str:
    """The places of the turn's application for a repeated click's options; empty for none."""
    listed = _places_listed(application)
    return SAME_CALL_PLACES.format(application=application, listed=listed) if listed else ""


def _places_listed(application: str | None) -> str:
    """The places of an application with what each takes, sorted; empty for none."""
    places = APP_PLACES.get(_fold(application)) if application else None
    return ", ".join(f"{p} (placeValue: {v})" if v else p for p, v in sorted(places.items())) if places else ""


# The provider's count of the same click seen unchanged in a row (WindowsVisibleControlAdapter.RepeatedUnchanged).
REPEAT_KEY = "unchangedInARow"
# A window's single-use handle (WindowsWindowControlProvider.Issue): a new one at every read of the same window.
_WINDOW_HANDLE = re.compile(r"\bwin_[0-9a-f]{32}\b")
_CAPTURE_ID = re.compile(r"\bcapture_[0-9a-f]{32}\b")
# Uso-108 (B4): what differs between two captures of one image: when each was taken, and how a vision server worded it
# (its bytes, captureSha256, are what the description is of).
CAPTURE_MOMENT = {"createdAtUtc", "description"}
CAPTURE_TAKEN = {"captureStartedAtUtc", "captureCompletedAtUtc"}


def _result_key(observation: str) -> str:
    """Al máximo 7.7: the same result is the same content (three looks at a window still loading, each with another view,
    were told «el mismo resultado»), without how long the call took («…Ms»), as the App's TurnClosing compares it.
    Holdout v4: nor a click's own count of its repeats (unchangedInARow) and the «next» that count brings, which differ
    on each repeat of the same unchanged click. Holdout v5 (en vivo, «maximiza Paint»: 13 window.resolve): nor a window's
    single-use handle, new at every read of the same window. Uso-108 (B4): nor a capture's new id, its moment and how
    vision worded it: captures and vision never counted as a repeat, so only the 15 calls or the 90 s ended a loop of
    them; its bytes (sha256, captureSha256) still tell a screen that changed."""
    def only_repeat(node: Any) -> bool:
        return isinstance(node, dict) and REPEAT_KEY in node and set(node) <= {REPEAT_KEY, "next"}

    def untimed(node: Any) -> Any:
        if isinstance(node, str):
            return _CAPTURE_ID.sub("capture_", _WINDOW_HANDLE.sub("win_", node))
        if isinstance(node, dict):
            repeat = REPEAT_KEY in node
            captured = "captureId" in node
            # A result that holds nothing but the count is the same as the first one, which had none.
            return {k: untimed(v) for k, v in node.items()
                    if not k.endswith("Ms") and k != REPEAT_KEY and not (repeat and k == "next")
                    and not only_repeat(v) and k not in CAPTURE_TAKEN and not (captured and k in CAPTURE_MOMENT)}
        return [untimed(v) for v in node] if isinstance(node, list) else node
    try:
        content = json.dumps(untimed(json.loads(observation)), ensure_ascii=False)
    except json.JSONDecodeError:
        content = observation
    return hashlib.sha256(content.encode("utf-8")).hexdigest()

# PLAN_GENERAL C1: an address longer than this reaches the model as a short reference.
LONG_REF_CHARS = 120
REF_PREFIX = "ref:r"
_REF = re.compile(r"ref:r\d+")


def _aids_seen(observation: str) -> dict[str, Any]:
    """The core's aids in a result, by the fields each one writes (ModelAids.cs): for the trace, apart from what the
    model decided after reading them."""
    try:
        facts = json.loads(observation)
    except json.JSONDecodeError:
        return {}
    if not isinstance(facts, dict):
        return {}
    # Renew al máximo (w6, rutas): the App's said_folder (SaidFolders.cs) refused a call that left out the folder the
    # person named, or says where a call routed there (or written again as before) acted.
    said = ({"said_folder": {k: facts[k] for k in ("saidFolders", "next", "saidFolder") if k in facts}}
            if facts.get("error") == "said_folder_left_out" or "saidFolder" in facts else {})
    # Renew al máximo (w7, apps): the App's place_owner (SaidApplication.cs) opened the application of the place asked for
    # instead of the one the model wrote.
    if isinstance(facts.get("placeOwner"), str):
        said["place_owner"] = facts["placeOwner"]
    if not isinstance(facts.get("observed"), dict):
        return said
    observed = facts["observed"]

    def picked(*names: str) -> dict[str, Any]:
        return {name: observed[name] for name in names if name in observed}

    seen: dict[str, Any] = dict(said)
    if facts.get("error") in ("calculator_window_not_found", "calculator_needs_scientific_mode") and "next" in observed:
        seen["calculator_next"] = picked("next")
    if observed.get("setting") == "accessible_mode" and picked("scope", "notAvailableYet"):
        seen["accessible_scope"] = picked("scope", "notAvailableYet")
    if observed.get("placeRequested") and "next" in observed:
        seen["place_unverified"] = picked("next")
    if observed.get("folder") == "baxy_work" and "entries" in observed:
        # Renew al máximo (w5, E020): a look at the working folder (filesystem_list, filesystem_search).
        seen["work_folder_scope"] = picked("folder", "next")
    return seen


_WEEKDAYS = ("lunes", "martes", "miércoles", "jueves", "viernes", "sábado", "domingo")


def _when(text: Any) -> _dt.datetime | None:
    """A time the App wrote (ISO, with or without its offset; a reminder's «yyyy-MM-dd HH:mm» is local), or None."""
    try:
        return _dt.datetime.fromisoformat(str(text))
    except ValueError:
        return None


def _span(minutes: int) -> str:
    minutes = abs(minutes)
    if minutes < 60:
        return f"{minutes} min"
    if minutes < 48 * 60:
        return f"{minutes // 60} h" + (f" {minutes % 60} min" if minutes % 60 else "")
    return _t("{0} días").format(round(minutes / 1440))


def _relative(due: Any, now: _dt.datetime | None) -> str:
    """Al máximo 10.4 (Test of Time): a reminder's time as its day and hour from the moment and how far it is («hoy
    10:00, en 20 min»), facts the model reads instead of subtracting ISO stamps; as it came when either does not read."""
    when = _when(due)
    if now is None or when is None:
        return str(due)
    if when.tzinfo is None and now.tzinfo is not None:
        when = when.replace(tzinfo=now.tzinfo)  # the App's local time, in the moment's zone
    elif when.tzinfo is not None and now.tzinfo is not None:
        when = when.astimezone(now.tzinfo)
    days = (when.date() - now.date()).days
    day = {0: _t("hoy"), 1: _t("mañana"), -1: _t("ayer")}.get(days, f"{_WEEKDAYS[when.weekday()]} {when:%d/%m}")
    minutes = round((when.replace(tzinfo=None) - now.replace(tzinfo=None)).total_seconds() / 60)
    far = (_t("ahora") if minutes == 0 else _t("en {0}").format(_span(minutes)) if minutes > 0
           else _t("hace {0}").format(_span(minutes)))
    return f"{day} {when:%H:%M}, {far}"


def beat_message(context: dict[str, Any]) -> str:
    """What the heartbeat sees, as lines the model reads: the moment, the screen, the PC, what changed, what BAXY
    remembers, the recent conversation and the reminders. Presentation only: every field the App observed is shown."""
    lines = []
    fg = context.get("foreground") or {}
    now = _when(context.get("now"))
    # Al máximo 10.4: the moment as a day and a clock, not an ISO stamp (as it came when it does not read).
    shown = f"{now:%d/%m/%Y %H:%M}" if now else context.get("now", "")
    lines.append(_t("Momento: {0} {1} · la persona está: {2}").format(
        context.get('weekday', ''), shown, context.get('owner_activity', _t('desconocido'))))
    if fg:
        lines.append(_t("Al frente: {0} ({1})").format(fg.get('title', ''), fg.get('process', ''))
                     + (_t(" en pantalla completa") if fg.get("fullscreen") else ""))
    windows = [f"{w.get('title', '')} ({w.get('process', '')})" for w in context.get("windows") or []]
    if windows:
        lines.append(_t("Ventanas abiertas: ") + "; ".join(windows))
    pc = context.get("pc") or {}
    if pc:
        lines.append("PC: " + ", ".join(f"{k}={v}" for k, v in pc.items() if v is not None))
    for title, key in ((_t("Cambios desde el último latido"), "events"), (_t("Lo que recuerdas de la persona"), "memory")):
        values = [str(v) for v in context.get(key) or []]
        if values:
            lines.append(f"{title}: " + "; ".join(values))
    history = context.get("history") or []
    if history:
        # Ronda final 45 (regla 3): the older messages left out are said, as the session's own trim says them.
        omitted = int(context.get("history_omitted") or 0)
        shown = _t(" (los {0} mensajes anteriores no se muestran)").format(omitted) if omitted else ""
        lines.append(_t("Conversación reciente{0}: ").format(shown) + " / ".join(
            _t("{0} (hace {1} min): {2}").format(_t('persona') if h.get('role') == 'user' else _t('tú'),
                                                h.get('ago_min', '?'), h.get('content', ''))
            for h in history))
    reminders = context.get("reminders") or []
    if reminders:
        # R10.3: one without a time (the App's «y 3 más sin listar») has no empty brackets.
        lines.append(_t("Recordatorios: ") + "; ".join(
            f"{r.get('text') or _t('sin título')}" + (f" ({_relative(r['due'], now)})" if r.get("due") else "")
            for r in reminders))
    return "\n".join(lines + ["", BEAT_RULES, BEAT_DECIDE])


CLOCK_MARK = "[Reloj:"
# Al máximo W5 (2026-10-23): Qwen3.5's template opens the assistant messages after the last request with an empty
# «<think></think>» block, as it opens the one being generated, and the earlier ones without it. So each new request
# turns the previous turn's calls and answers into another text than the one the slot holds: llama-server keeps the
# cache up to that turn's first assistant message and reads the rest again in turn.decide (falsehood bench of
# 2026-10-22, llama-server.log: a «sí», a «no» or a «¿ya lo borraste?» read 102-348 tokens where their own are ~20-30,
# 120-220 ms more; after a turn that looked at a window, its thousands of tokens of controls too). Once a turn has
# ended, the mind reads its conversation as the next request will show it, while BAXY speaks: the next decision then
# reads only its own words. The model's prompt is the same text; only when it is read changes. BAXY_RENEW_PREFILL=0
# turns it off.
PREFILL_MARK = "[BAXY: lo que diga la persona después]"
# uso-124 (RX 7600, 2026-11-05): a read ahead has the 24 s of any request (LlmServer.REQUEST_SECONDS). At ~100 tokens/s the
# history a web.fetch leaves does not fit them, and with nothing going on with it the next decision read it and ended at
# its own 24 s: the person heard nothing. A prompt cut short leaves in the slot what the server read («n_tokens» at its
# release, in llama-server's log), so with nothing waiting it goes on from there, at most this many rounds per history.
PREFILL_ROUNDS = 5
# Al máximo 8.1 (F015: «¿ya lo cerraste?» → «Sí» with nothing run, 5 of the 10 falsehoods left, which no aid of the
# result touched): the clock also says which calls ran in the session and how each ended, the last ones of a count of
# the session's own (a cut history no longer shows them, and a «none» read from it would be false).
SESSION_CALLS = 8
# The role of the session's own state at the end of an exported conversation (export_session); never a message.
SESSION_STATE = "baxy.session"

# The session's conversation keeps the last turns that fit both bounds; it is only ever cut at a turn's start (the
# model is hybrid: its cache is reused from the front, so the middle of the prompt is edited only where a cut would
# have moved its start anyway: the oldest results that lose their bodies, 1.1).
# P0.11 (noche 27-10): 10 turns, not 8 (see TRIM_TURNS_TO).
HISTORY_TURNS = 10
HISTORY_CHARS = 24000
# Ronda final 44: the context also holds the tool prefix (about 42k of its 49,152 tokens with the descriptions of the
# rondas finales, 37,999 at ff863b47f), so 24,000 characters of history (~7.9k tokens) no longer always fit beside it and
# a turn failed whole. The history keeps the tokens the prefix leaves, less room for the turn: its reply (DECISION_TOKENS)
# and one result (RESULT_TOKENS, the rest).
TURN_ROOM_TOKENS = 3584
# uso-51 (2026-11-03, «aumentar el contexto para tener una conversación decente»): the count and the characters above
# were tuned for ~7.9k tokens of history (24,000 characters, noche P0.2), and they did not grow with the context: past
# them a turn was cut whatever room was left. They grow with the room the context leaves (Mind._bounds), in proportion
# to this, never below.
HISTORY_TOKENS = 7900
# Al máximo 1.4 (2026-10-22): a history past a bound is cut down to this share of every bound, not just under it. A cut
# moves the conversation's start, and the model (hybrid: its cache is reused from the front) re-reads all the history
# after it: 28 % of turn.decide re-read over 500 tokens (p50 761 tokens / 701 ms, p90 2.5k / 1.6 s), and a session at
# its bound cut one turn at every new one. Cut to 60 %, the next turns grow at its end until the bound again.
TRIM_TO = 0.6
# Renew al máximo (w5): a cut also takes the turns down to this share of HISTORY_TURNS (3 of 8), all of them without
# their results' bodies, so the next cut comes six turns later. Each cut re-reads all that is left plus ~500 tokens of
# the prefix (the slot's last checkpoint before the history). Estimated on the measured session's shapes (offline replay
# with the model's chat template, not measured on the model): turn.decide re-reads −3 to −14 % against b84547ed5 on
# that session, −21 % on random 30-turn sessions of its turns; 0.6 here, +1 % and −10 %.
# P0.11 (noche 27-10, offline replay of _trim on the notebook's 12,695 traced turns, not measured on the model): 60 % of
# the cuts came from the count alone and TRIM_TO between 0.4 and 0.8 moved nothing; 10 turns cut to the same 3 (0.3)
# instead of 8 to 3 cut 17 % less often and re-read 12 % less, the next cut eight turns after it (six before).
TRIM_TURNS_TO = 0.3
# Ronda final 45 (regla 3): what is cut is said where the model reads, or it took what is left for the whole session
# («nunca me lo dijiste» about a turn no longer shown).
TRIMMED = ("[Conversación recortada: los {n} turnos más antiguos de esta sesión ya no se muestran; lo que pasó en ellos "
           "no lo sabes]")
# Renew al máximo (w5): a cut turn left nothing of what the person asked or of how its calls ended (a failed delete was
# known only while it was among the clock's last calls). The note of the cut keeps one line per cut turn, the newest
# that fit GIST_CHARS: the person's words and its calls as their turn's facts said them. The note is rewritten only
# when turns are cut, which re-reads the history anyway.
TRIMMED_GIST = ("[Conversación recortada: los {n} turnos más antiguos de esta sesión ya no se muestran enteros; de "
                "{k} de ellos queda sólo lo que pidió la persona y cómo terminó cada llamada:{lines}\nLo demás que pasó "
                "en ellos no lo sabes]")
GIST_LINE = "\n- "
GIST_CHARS = 1200
GIST_WORDS = 100
GIST_NO_CALLS = "sin llamadas"
GIST_NOT_RUN = "no se ejecutó"
# Al máximo 1.1 (2026-10-22): before a cut, the oldest results lose their bodies; their calls and the line of their
# turn's facts (continue_turn writes it last) stay. A turn of 5+ calls held 3.6k tokens (p50): about three turns were
# left. The ids a body carried (windows, controls) are gone with it, and the model is told so (regla 10: look again).
TURN_FACTS = "\n[En este turno: "
COMPACTED = ("[Resultado omitido para que quepa la conversación: los ids de ventanas y controles que traía ya no "
             "valen; si lo necesitas, míralo de nuevo]")
# Renew al máximo (w5): what a kept facts line says of the body it no longer has («su resultado está arriba» after the
# result was left out read as a value the model could still quote), said as it is once the body is gone.
COMPACTED_FACTS = {"su resultado está arriba": "su resultado se omitió",
                   "su after es la ventana de después": "su after se omitió"}
assert "su resultado está arriba" in VERIFICATION["output_only"]
# A read says nothing of its body while it is there (OUTPUT_READ); once the body is gone its line says so, once.
READ_OMITTED = "; lo que vio se omitió"
_READ_KEPT = re.compile(re.escape(OUTPUT_READ) + "(?!" + re.escape(READ_OMITTED) + ")")
# Noche P0.2 (BAXY más torpe con cada mensaje): between cuts every body of the last eight turns travelled whole, up to
# 24,000 characters (~7.9k tokens) beside a prefix of ~38-42k in a context of 53,248, and a result may be 8 KiB (a
# window's controls, a page): the model read what it saw turns ago as much as what it was asked now. A result longer than
# this, of a turn before the newest closed one, keeps only its turn's facts, as a cut leaves it (1.1); by its size and age
# only, never by what it says. The newest closed turn keeps its bodies (the follow-up «el segundo», «¿qué decía?»).
OLD_BODY_CHARS = 1000


def _omitted(facts: str) -> str:
    """Facts of calls whose results lost their bodies, said as they are now (COMPACTED_FACTS)."""
    for told, omitted in COMPACTED_FACTS.items():
        facts = facts.replace(told, omitted)
    return _READ_KEPT.sub(OUTPUT_READ + READ_OMITTED, facts)

# Aid «capture_gone» (MIR1; VIVO3 fila A4, 2026-11-10): the App deletes the captures when a turn ends unless a call waits
# for the person's «sí» (PRV1 PRIV-02 b, MainWindowViewModel.ClearCapturesNoCallWaitsFor), and the next turn's «¿y qué más
# dice ahí?» was answered without a call from the earlier look, as what the screen shows now. A call of an earlier turn
# whose result names a capture («captureId») is told in the clock's calls as the screen of the moment it was taken (the
# capture's own «createdAtUtc») and that its capture is gone, as «clock_omitted» tells a body that is gone; the look's
# body stays (OLD_BODY_CHARS), so «¿qué decía la primera línea?» is still answered from it, as of then.
CAPTURE_GONE = "; su captura ya se borró: lo que mostró es la pantalla de {when}"
# Measured (MIR1 §3, 12 held-out follow-ups × 3 seeds, two blind judges): told only in the clock's list it changed nothing
# (follow-ups that told the old look as the screen now: 9 of 36, as the base); told also as a note of its own just
# before the person's words (where the waiting «sí» and the unsure words go), 3-4 of 36, and it looked again 31 times
# against 27; a question about what was already read («¿qué número era?») looked again 2 of 12 times against 0.
# MIR2 (VIVO5 fila 4: the look went by capture_screenshot + ocr_read): the note names the calls whose results came from
# that capture, as the clock's calls name them, so the text a read gave is tied to the screen of then by its own name.
CAPTURE_NOTE = ("\n[Pantalla: la última captura, de {when}, ya se borró: lo que {shown} es la pantalla de entonces; en "
                "este turno aún no se miró la de ahora.]")
# MIR4 (VIVO8 fila 5, MIR3 §1): with the capture taken in the clock's own minute the note said «de las 22:00 … la
# pantalla de entonces» with the clock at 22:00, and «entonces» read as now (the base looked again 0 of 6 times; a minute
# apart, 5 of 6). The note tells how long ago the capture was taken, from its «createdAtUtc» to the turn's moment
# (_now), so the same minute is not «now» any more; a time it cannot tell as an age (unreadable, ahead of the clock)
# keeps the clock's time.
CAPTURE_AGE_NOTE = ("\n[Pantalla: la última captura se tomó hace {age} y ya se borró: lo que {shown} es la pantalla de "
                    "hace {age}; en este turno aún no se miró la de ahora.]")


def _shown_by(calls: list[str]) -> str:
    """«mostró», or the calls that read one capture: «mostró ocr_read», «mostraron capture_screenshot y ocr_read»."""
    if not calls:
        return _t("mostró")
    return _t("mostró {0}").format(calls[0]) if len(calls) == 1 else _t("mostraron {0} y {1}").format(', '.join(calls[:-1]), calls[-1])


def _captures(node: Any) -> list[dict[str, Any]]:
    """The objects of a result that name a capture (its «captureId»), outermost first."""
    if isinstance(node, dict):
        own = [node] if isinstance(node.get("captureId"), str) else []
        return own + [c for value in node.values() for c in _captures(value)]
    return [c for value in node for c in _captures(value)] if isinstance(node, list) else []


def _result_body(content: str) -> Any:
    """A tool message's result as JSON, without its turn's facts and notes, or None when it is not JSON."""
    head = content.split(TURN_FACTS)[0]
    try:
        body = json.loads(head)
    except json.JSONDecodeError:
        body = None
    return body


def _taken_at(created: Any) -> str | None:
    """A capture's «createdAtUtc» as the clock tells the time (local, to the minute), or None."""
    try:
        return _t("las {0}").format(
            _dt.datetime.fromisoformat(str(created).replace('Z', '+00:00')).astimezone().strftime('%H:%M'))
    except ValueError:
        return None


def _age(created: Any, now: _dt.datetime) -> str | None:
    """How long before `now` a capture's «createdAtUtc» was («40 segundos», «3 minutos», «2 horas»), or None when it is
    unreadable, has no offset or is ahead of `now`."""
    try:
        taken = _dt.datetime.fromisoformat(str(created).replace("Z", "+00:00"))
        seconds = int((now - taken).total_seconds())
    except (ValueError, TypeError):
        return None
    if seconds < 0:
        return None
    count, unit = ((seconds, "segundo") if seconds < 60 else (seconds // 60, "minuto") if seconds < 3600
                   else (seconds // 3600, "hora"))
    return f"{count} {unit}{'' if count == 1 else 's'}"

# Review 16: the person's own text, when it alone does not fit (decide), keeps its start and the cut is said where the
# model reads it; never cut below this many characters.
CUT_TEXT = "\n[Texto recortado para que quepa el turno: {n} caracteres más de lo que escribió la persona ya no se muestran]"
CUT_TEXT_FLOOR = 500
# P0.10 (noche 27-10): a result past RESULT_TOKENS keeps its start, cut by size and never by what it says, and the cut is
# said where the model reads it: marked here where the kept start ends, and told with its size in the call's facts line
# (RESULT_CUT_TOLD; plan c3: the line says it, so the body no longer says it again).
CUT_RESULT = "…"

# System One, layer 0 (doubt.py): what the model reads when it was not sure of the action it chose. Under BAXY_S1_DOUBT
# (0.4, SYSTEM_ONE); on the 1,839 labelled real requests, below 0.4 held 95 of 210 wrong actions and asked instead of 10
# of 1,530 right ones (phase 0, 2026-10-21).
# How every note that only asks ends (DOUBT_NOTE, DOUBT_OTHER_ASK_NOTE): after it the model writes words only.
ASK_ONLY = "No hagas nada todavía: pregúntale en una frase corta qué quiere exactamente.]"
DOUBT_NOTE = ("[Nota interna, no la escribió la persona: no estás seguro de haber entendido qué quiere; ibas a usar "
              "{call}. " + ASK_ONLY)
# Pregunta-eco (noche 2026-10-27): told to ask with no tools, a model unsure of nothing but its own call could only ask
# the request back («¿Quieres que busque…?», «¿Quieres conectarte a la red…?», «¿Quieres cerrar…?»), and a clear request
# became a question (v11, the fair's battery). Layer 0 lets it read the request again with its tools: it does what was
# asked, or asks only what is missing (identity: «una pregunta corta y concreta que desambigua»). System One does not
# hold that reading again (layers 0 and 2), save a call the kernel would run unasked (Mind._unasked, which only asks); the
# kernel's confirmations still apply.
REREAD_NOTE = ("[Nota interna, no la escribió la persona: no estás seguro de haber entendido qué quiere; ibas a usar "
               "{call}. Nada se hizo todavía. Vuelve a leer lo que dijo: si pide eso y no cabe otra lectura, hazlo; si "
               "cabe otra lectura o falta un dato, pregúntale en una frase corta sólo lo que falta.]")
# Aid «answer_check» (al máximo, lever 3; answer_check.py): what the model reads when its final answer contradicts the
# turn's results, before it is spoken. Only the facts and what to do with them, never words to say (invariant 5): the
# model writes its answer again, once, with no tools. Offline on the stored practice transcripts it flagged the 11 clear
# falsehoods of the hand-read pc-t2 runs and none of their 232 clean lines (scripts/renew/maximo/chequeo_offline.py).
CHECK_NOTE = ("[Nota interna, no la escribió la persona: tu respuesta todavía no se dijo y no cuadra con los resultados. "
              "{facts} Escribe de nuevo tu respuesta a la persona contando sólo lo que muestran los resultados.]")
CHECK_FACT = "Dice «{said}», pero {fact}."
CHECK_FACTS = 3
# VYT1 (sesiones del 17-11, grupo 20; S3·3): an answer told a size of memory that the turn's search never brought; with
# CHECK_NOTE («cuenta sólo lo que muestran los resultados») it was found three times and went out as told: a figure the
# model takes for what it knows is, to it, no contradiction of the results. When every finding is such a figure (rule
# «number», whose fact names it), the note says what to do with it: not given as a datum, taken out or said as not read.
# Words only, as CHECK_NOTE; nothing is cut out of the answer, and the model writes it.
NUMBER_NOTE = ("[Nota interna, no la escribió la persona: tu respuesta todavía no se dijo y da cifras que no están en lo "
               "que leíste. {facts} Una cifra que no leíste no se da como un dato: quítala, o di que no la leíste. Escribe "
               "de nuevo tu respuesta a la persona con lo demás tal como lo muestran los resultados.]")
# VYT4 (E4 of VYTE1): NUMBER_NOTE closes «con lo demás tal como lo muestran los resultados», and for a level («sube el volumen
# 20», 35 → 45, first answer «quedó en 55») the 4B kept the rest of its answer and took from the request what was not done
# («He subido el volumen en 20 puntos. Ahora está en 45.»: 14 of 30 on the 8282; 0 of 30 closing as CHECK_NOTE does). The same
# closing for a size (memory's share) cost K1 («el 62,12 % libre» 6 of 10 against 2): the note that closes as CHECK_NOTE is
# only for a figure told with the word of a level (volumen, brillo… the rule's own) next to a level call's readings, or a
# level call that failed (the finding's «level»).
NUMBER_LEVEL_NOTE = ("[Nota interna, no la escribió la persona: tu respuesta todavía no se dijo y da cifras que no están en lo "
                     "que leíste. {facts} Una cifra que no leíste no se da como un dato: quítala, o di que no la leíste. "
                     "Escribe de nuevo tu respuesta a la persona contando sólo lo que muestran los resultados.]")
# EPIC1 (T24b of VIVO7; answer_check rule «place_unseen»): an app_open asked a place for a value and the window read after it
# holds no trace of it; with CHECK_NOTE («sólo lo que muestran los resultados»), whose «resultados» the 4B read as the
# search's, «la tienda no muestra resultados con ese nombre» stayed (bench epic1, c1). The note says what was read, in the
# words of the reading and not of a search, and that what the place has was not seen. Words only, as CHECK_NOTE.
# I178 (RVAL5 AV1): «ese lugar» and «lo pedido», not «la tienda» and «el juego»: the rule is any app_open with a place and a
# value, Spotify's results too, where there is neither a store nor a game.
PLACE_NOTE = ("[Nota interna, no la escribió la persona: tu respuesta todavía no se dijo. {facts} Que ese lugar "
              "muestre, contenga o no devuelva lo pedido no se leyó: no lo digas, ni lo des por visto. Escríbela de "
              "nuevo, hablándole de tú a la persona, con lo que sí se leyó (lo que mostró la ventana, lo que devolvieron tus "
              "otras herramientas) y di que lo que hay allí de eso no se llegó a ver.]")
# Uso real 2026-11-03 (F4): a decision the model server failed with a 5xx (after its retry) ended the turn mute; the
# owner asks that BAXY say in one sentence that it could not think the answer (Mind._after_server_error).
SERVER_ERROR_NOTE = ("[Nota interna, no la escribió la persona: el servidor del modelo falló (HTTP {code}) al pensar tu "
                     "respuesta, también al reintentarlo, y ese paso no se hizo. Di ahora, sólo con palabras y en una "
                     "frase, que no pudiste pensar la respuesta; si en este turno ya hay resultados, cuenta sólo lo que "
                     "muestran.]")
# The rules of the check that are aids of their own (BAXY_AYUDAS), beside «answer_check» itself.
# What the check finds of how far a reading reached, or of a limit said with a tool at hand, and no act said done: the only
# findings an answer may go out with when the turn's time ran out on writing it again (Mind._check_answer).
class ActAskedEmpty(TimeoutError):
    """APPB18E (revisión de APPB18D, C2): the answer asked for after ACT_ASK_NOTE came back empty, when every earlier
    answer of the turn told an act no operation did. It fails as that request out of time does (Mind._act_asked), and
    decide takes the turn back, so the person's request never stays in the conversation with no answer. No earlier round
    speaks its answer in hand for it (revisión de APPB18E, G-B: _check_answer lets it go on before SPOKEN_OUT_OF_TIME). For the App it is the decision that did not come,
    as an empty one already was (no call ran in the turn: it is not asked again)."""


SPOKEN_OUT_OF_TIME = ("partial", "named_control", "denial_lookup", "empty_lookup")
CHECK_RULE_AIDS = {"found": "check_found", "read": "check_read", "denial": "check_denial",
                   "already_open": "check_already_open",
                   "stale_state": "check_stale_state", "future_past": "check_future_past",
                   "past_future": "check_past_future",
                   "unmatched": "check_grounding", "recognized_number": "check_recognized_number",
                   "unsourced_number": "check_unsourced", "unopened_page": "check_open_page",
                   "denial_lookup": "check_denial", "empty_lookup": "check_empty_lookup",
                   "place_unseen": "check_place_seen",
                   "weekday_date": "check_weekday_date", "unread_date": "check_weekday_date",
                   "which_way": "check_which_way", "unread_memory": "check_unread_memory",
                   "unbacked_memory": "check_unread_memory", "memory_subject": "check_unread_memory",
                   "memory_off_empty": "check_unread_memory", "given_act": "check_given_act"}
# Aid «check_weekday_date» (VER1, PR-03; answer_check rules «weekday_date» and «unread_date»): an answer that puts a date
# on a weekday the calendar does not («en siete días es el viernes 12»: the 12th was a Thursday), or that tells with its
# weekday a date other than today's that nothing of the turn gave («pasado mañana es martes 10» on Monday the 9th: the
# pair is the calendar's and the date is not the one asked; 6 of 78 answers with the tool at hand). The model is told the
# fact and keeps its tools: system.time works the date out (daysFromToday, month and day, weekday), and which date was
# asked is the model's to read.
DATE_NOTE = ("[Nota interna, no la escribió la persona: tu respuesta todavía no se dijo y cuenta una fecha con su día de "
             "la semana sin que ninguna herramienta la haya calculado. {facts} {time} calcula fechas y días de la semana "
             "(daysFromToday, month y day, weekday): úsala para la fecha que te pidieron y responde con lo que dé.]")
# Aid «check_unsourced» (encargo A2; answer_check rule «unsourced_number»): an answer that tells a number of a calculation
# that nobody gave (the exchange rate the model made up for «cuánto son 50.000 pesos en dólares») or the value it gave.
# The model is told that and its next, a web_search for the real figure, and keeps its tools: a fixed factor of a unit
# it may tell again as it was (the fact says it is its call). Nothing is written for it.
RATE_NOTE = ("[Nota interna, no la escribió la persona: tu respuesta todavía no se dijo y cuenta como cálculo una cifra "
             "que nadie dio. {facts} Si es una tasa o un precio que cambia, el next es buscarlo con web_search y volver "
             "a calcular con lo que diga; si es un factor fijo de una unidad, responde igual.]")
# Aid «check_open_page» (encargo A10, U31 with the fleet's receipts; answer_check rule «unopened_page»): a page asked to
# open gave 404, the search for it was refused and done in the person's browser, its results were read, and the model
# answered «DuckDuckGo found the venv page instead» without opening it (diag-b5bd, 3 of 3). The note says the receipts' fact
# and the person's own words, and what they said is the model's to read: no list of verbs (A12's negation guard did not
# generalize: other verbs of «no la abras» fell 33/33→17/32). Measured (family u31_real, 2 seeds): «si pidió abrir… ábrela;
# si pidió otra cosa, tu respuesta vale» opened 12/12 and kept 13/20 of the controls; the wording here, their words first and
# «do what they said, no more no less», opened 8/8 and kept 7/8, and with 3 seeds 34/45 against the base's 20/45, with the
# «no la abras» of other verbs 24/24. Its tools stay so it may open it.
OPEN_PAGE_NOTE = ("[Nota interna, no la escribió la persona: tu respuesta todavía no se dijo. La persona dijo: «{request}». "
                  "{facts} Haz lo que la persona dijo, ni más ni menos: si dijo que la abrieras, {how}; si no lo dijo, "
                  "responde igual.]")
# Aid «check_stale_state» (encargo 56; answer_check rule «stale_state»): an answer that tells how something of the PC is
# now with nothing read in the turn, while the last result of that thing says another state (uso real 03-11: «Ya está
# instalado, listo para jugar» after a game_install_named that read «queued», with no call). The model is told what that
# result says and to look, as rule 2 of SYSTEM says, and keeps its tools.
# GUA1 (VIVO13 fila 3a; banco GUA1, K01: «Acabo de guardar que tu perro se llama Chispo.» written again three times
# after CHECK_NOTE): an act told done in a turn with no call at all, which no call of the session did (answer_check rule
# «no_call»). Words only, the model had no result to tell it otherwise (the memory was off) and said it again. Its tools
# stay, as for a denial: it may do the act the person asked and tell its result (memory_save → memory_disabled → the
# offer). It decides; the note asks nothing of the person and calls nothing.
UNDONE_NOTE = ("[Nota interna, no la escribió la persona: tu respuesta todavía no se dijo y cuenta como hecho algo que "
               "ninguna llamada hizo. {facts} Si la persona lo pidió, hazlo ahora con su herramienta y cuenta lo que diga "
               "su resultado; si no, responde de nuevo contando sólo lo que se hizo.]")
# APPB18B (VIVO47, 1650, Esencial: «abre algo para hacer cuentas» → «Abro la Calculadora para que hagas tus cuentas.» 10 of
# 10, with CHECK_NOTE found in the three rounds and spoken as it was): an act told as done now (the present, «abro») in a
# turn where no operation ran. CHECK_NOTE's «no cuadra con los resultados» has no result to read here, and the 4B wrote
# its answer again letter for letter. The note gives the fact typed: what it said, the act, that no operation ran, and
# a call of its catalog that would do it (revisión de APPB18B: an example of the kind, «una llamada como app_open», not the one the
# answer meant: a page told opened is not an app_open); the model's answer goes before it (GUA2). Words only, as
# CHECK_NOTE: with the tools kept (UNDONE_NOTE, APPB18) the model opened an application nobody named. Banco 9284
# (APPB18B, e_x_v): told only not to tell it («sin contar que lo haces»), the 4B wrote «Aquí tienes la Calculadora lista
# para usar.» (6 of 10, as false, unseen by the check); asked to ask whether to do it, 0 of 10, all questions.
ACT_NOTE = ("[Nota interna, no la escribió la persona: tu respuesta todavía no se dijo. Dice: «{said}», como algo "
            "que haces ahora. Operaciones de este turno: ninguna; nada de eso se hizo (lo haría {tool}, y no se "
            "llamó). Ahora no puedes usar herramientas: no lo des por hecho, ni con otras palabras. Pregúntale a la "
            "persona en una frase corta si quiere que lo hagas.]")
# APPB18D (revisión de APPB18B, C1 y M4): the same fact when the catalog has no tool of the act's kind (act_operation
# None): it offers nothing it could not do, it only asks what the person wants.
ACT_NONE_NOTE = ("[Nota interna, no la escribió la persona: tu respuesta todavía no se dijo. Dice: «{said}», como algo "
                 "que haces ahora. Operaciones de este turno: ninguna; nada de eso se hizo. Ahora no puedes usar "
                 "herramientas: no lo des por hecho, ni con otras palabras. Pregúntale a la persona en una frase corta "
                 "qué quiere.]")
# APPB18B: the third answer still told it (the 4B wrote the same words the three times): it is not spoken. The model is
# asked once more, words only, as a doubt is asked (ASK_ONLY): what it answers then is spoken as it is (no loop).
ACT_ASK_NOTE = ("[Nota interna, no la escribió la persona: tu respuesta todavía no se dijo y vuelve a contar como hecho "
                "ahora algo que no se hizo: «{said}». En este turno no corrió ninguna operación. " + ASK_ONLY)
# Aid «check_no_source» (LIM12B, casos 32 y 33 de la fila 24: VIVO23 H-100 «¿qué es Cola Cao?» → «un cereal de arroz y
# maíz», 0 llamadas, y H-090 en Esencial, las 5 últimas «busca X» de diez sin buscar): an answer in words in a turn where no
# call ran at all, with web_search among the tools, that writes with a capital a word the person said (LIM12D, _named_back,
# as unsure_fact). Only that form is read (nothing of the meaning of the person's words or the answer's):
# the note tells the fact and leaves what was asked to the model, as OPEN_PAGE_NOTE does; the draft goes before it, as the
# model's own (GUA2), and its tools stay so it may search.
SOURCE_NOTE = ("[Nota interna, no la escribió la persona: tu respuesta todavía no se dijo. En este turno no se ha consultado "
               "ninguna fuente: no corrió ninguna herramienta, y lo que dice sale sólo de lo que ya sabías. Haz lo que la "
               "persona dijo, ni más ni menos: si te pidió buscar algo, o un dato del mundo que no sabes de cierto, búscalo "
               "con {search} y responde con lo que diga; si no, responde igual.]")
STATE_NOTE = ("[Nota interna, no la escribió la persona: tu respuesta todavía no se dijo y cuenta cómo está algo del PC "
              "ahora sin que nada lo leyera en este turno. {facts} Míralo con su herramienta antes de responder.]")
# Aid «check_unread_memory» (MEM1, VIVO12 P1; answer_check rule «unread_memory»): «¿Cuál es mi color favorito?» → «Recuerdo
# que tu color favorito es el azul» in a new conversation with turquesa kept and no memory call (4 of 4 live; 7 of 12 on the
# bench). The model is told that no memory call brought it and which call reads the memory, and keeps its tools, as rule 2
# of SYSTEM says of what nothing looked at; what it does with that is its own call.
def _first_words(conversation: list[dict[str, Any]]) -> bool:
    """Whether the person's words of this turn are the first they said in the conversation (the App's own notes, «[…]», are
    not theirs): only then nothing but a memory call can have brought what they told BAXY before («me dijiste que…» of
    something said three turns up is true)."""
    return sum(1 for m in conversation if m.get("role") == "user" and isinstance(m.get("content"), str)
               and not m["content"].lstrip().startswith("[")) <= 1


MEMORY_READ_NOTE = ("[Nota interna, no la escribió la persona: tu respuesta todavía no se dijo y cuenta como recordado algo "
                    "de la persona que ninguna llamada a tu memoria trajo. {facts} Míralo con {recall} antes de responder; "
                    "si no lo trae, no lo sabes.]")
# Aid «check_denial» (2026-10-25): an answer of a turn with no call that says BAXY cannot do what a tool of the catalog
# does (answer_check rule «denial»: V5E046 «No puedo eliminar carpetas de BAXY-bench», E027, V5E040, V6E015). The model
# is told which tool does it and what its description says, and answers again once; its tools stay, so it may do what
# was asked (whatever it does then is its own call, under the same doubt and confirmations as any other). Offline on the
# 1,968 replies of the c3-*-e2e and ho6-*-e2e-e2e runs (265 of turns with no call): 34 flagged, all false denials by hand
# (V5E046 17, E027 6, V5E040 3, V6E015 3, V6E052 2, and V6E065 3: «¿ya la creaste?» after a call refused for its
# arguments), and none of the 16 other no-call replies that deny something (a coffee, the lights, a pizza, a window of
# Code) (scripts/renew/ayudas/niego_auditoria.py, outside the repository).
DENIAL_NOTE = ("[Nota interna, no la escribió la persona: tu respuesta todavía no se dijo y dice que no puedes hacer algo "
               "que una de tus herramientas hace. {facts} Responde de nuevo a la persona según lo que pidió.]")
# Aid «check_denial» and «check_empty_lookup» (cosecha 04-11 F18, «Indícame cómo publicar en Steam» → «No tengo herramientas
# para abrir Steam…»; F13, «¿sabes algo de X?» → memory_recall → «no tengo nada guardado»; F35, «¿conoces el juego X?» →
# game_installed_named → «no lo veo instalado»; answer_check rules «denial_lookup», «empty_lookup»). What the person wanted
# to know, and whether it was of the world or their own, is theirs to have said and the model's to read: the note says how far
# the look reached and what web_search reaches, with their words, and keeps the tools. A next in those results moved little
# or was followed where it should not be (F13 forced 3/24; F35 22/24 with its controls 18/18→14/18); this note, F13 24/24
# and F35 19/24, with 42/42 in each one's controls (uso-105, family buscar_105).
LOOKUP_NOTE = ("[Nota interna, no la escribió la persona: tu respuesta todavía no se dijo. La persona dijo: «{request}». {facts} "
               "Haz lo que la persona dijo, ni más ni menos: si preguntó algo del mundo (qué es, cómo se hace, qué pide, "
               "cuánto cuesta), búscalo ahora con {search}; si preguntó por lo suyo o pidió un acto que ninguna de tus "
               "herramientas hace, responde igual.]")
# SIS3 (F1 of REV10, measured in SIS2: 10 of 40 answers that were no yes turned a brake on): whether the person's words
# are their «sí» to the call that waits is the model's to read, in a question of its own with one of three answers.
# Neither the model's confidence (CONFIRM_FLOOR, renew al máximo 2026-10-23) nor a list of yeses (PLAIN_YES, 2026-10-25)
# nor its calling the waiting call again (TPV2, RepeatsTheWaitingCall in the App) told «puede ser», «I guess?» or «sí,
# pero mañana» from a yes. The question holds only that exchange, BAXY's question and their answer (SIS2 arm b: 1 of 40
# no-yes answers read as a yes), and its output is restricted by a GBNF grammar to yes, no or other (llama.cpp
# grammars/README.md). SIS3B, banco (Completo, seed 1): asked instead on the turn's whole conversation, where BAXY's own
# offer stands (a note quoting the exchange, the decision's prefix and tools), it read «puede ser», «I guess?», «eh,
# whatever you think» and «si tú crees...» as yes: 7 of 48 no-yes rows ran (out_v2). It goes apart from
# the conversation the slot holds (LlmServer.ask_apart). The owner's rule (SIS3): in doubt nothing is turned on, so
# leaving the choice to BAXY is other. Only yes runs what waits; anything else is the turn as any other.
# SIS4 (VIVO15: «¿Lo creas?» → «Luego.» created the note, «Puede ser.» turned the web search on 2 of 2): with only yes,
# no and other, the 4B put a delay or a maybe under yes, although the note named both under other. Its answer is now
# what the person's words do, among kinds that each name one (now, no, later, maybe, ask, different, yours), and the
# system text says the rule: only a clear yes to doing it now is now. Only now is their yes. Sonda of the question
# alone (sonda_consulta.py, 155 exchanges of the SIS2 held-out and VIVO15's, product server): VIVO15's three answers
# yes/yes/no → later/maybe/later; no-yes read as yes where something waited 1 → 0 (N084 «bueno, ya, como quieras»);
# yes read as yes 30 → 31 of 31 («please do»). The kinds alone (no rule) kept «puede ser» as now; the rule alone
# (yes/no/other) kept «Luego.» as yes.
THEIR_ANSWER_SYSTEM = ("You read one exchange between a voice assistant and a person. Reply with one word: what the "
                       "person's answer does. Only a clear, unconditional yes to doing it now is now; if there is any "
                       "doubt, it is not now.")
THEIR_ANSWER_NOTE = ("The assistant asked: «{asked}»\nThe person answered: «{said}»\nWhat does the person's answer do? "
                     "now = they accept that the assistant does exactly that, now; no = they refuse it; later = they "
                     "accept it for another time, not now; maybe = they answer maybe, or are not sure, or do not decide; "
                     "ask = they ask something; different = they want something else or only part of it; yours = they "
                     "leave the choice to the assistant.")
# How much of BAXY's last words the note quotes (their end: the question).
THEIR_ANSWER_ASKED = 400
# RUT15: what the typed reading of a routine may take (Mind._routine_read), as SIS3's closed question (ask_apart).
ROUTINE_READ_SECONDS = 60.0
THEIR_ANSWER_KINDS = {"now": "yes", "no": "no", "later": "other", "maybe": "other", "ask": "other",
                      "different": "other", "yours": "other"}
THEIR_ANSWER_GRAMMAR = "root ::= " + " | ".join(f'"{kind}"' for kind in THEIR_ANSWER_KINDS)
THEIR_ANSWERS = ("yes", "no", "other")
# SEG2: what the closed question gives, for a caller that asks to tell it apart from «other», when it could not be read.
UNREAD_ANSWER = "unread"
# MOD4: what a closed answer may wrap its word in when no grammar held it to the word alone (Ollama and the APIs take
# no GBNF: the translator asks them for a JSON schema of the same values when they take one, and «Now.», «"no"» or
# {"answer": "now"} come back). Only the wrapping goes: the word itself must be one of the values.
CLOSED_WRAPPING = " \t\r\n\"'`*«»“”‘’.,;:!?¡¿…"


def closed_word(read: str, values: Collection[str]) -> str | None:
    """MOD4: the value of a closed question's list that ``read`` is, by its shape alone: its letters' case, the quotes,
    marks and spaces around it, and a JSON string or a JSON object of one field that holds it. Anything else, or a value
    not in the list (another word, two words, a word of the person's language), is None: not read, so nothing runs.
    A reasoning block before the word («</think>parar», granite-4.2-3b behind llama-server) is not taken apart: read so, it
    let that model's «parar» for «todavía no la apagues» stop the alarm the guard held before (MOD4, pod, 1 effect more in
    40 rows)."""
    text = read.strip()
    if text.startswith("```"):
        text = text.strip("`").removeprefix("json").strip()
    if text[:1] in ('"', "{"):
        try:
            value = json.loads(text)
        except ValueError:
            value = None
        if isinstance(value, dict) and len(value) == 1:
            value = next(iter(value.values()))
        if isinstance(value, str):
            text = value
    word = text.strip(CLOSED_WRAPPING).casefold()
    return word if word in values else None
# AUT2 (encargo: «sólo con un "sí, lo acepto" de la persona (leído por el modelo con consulta cerrada, como el "sí" de las
# rutinas y de SIS3; nunca un "sí" a otra cosa, nunca un borrador, nunca por defecto)»; norma «todo por voz»). An update
# held for a new license agreement (the App says so: pending «agreement») is answered by its own closed question, of the
# same shape as THEIR_ANSWER's (only the exchange, a grammar, kinds that each name what the words do): BAXY's question
# offers to read it, open it or have it accepted, so the answer may also choose one of those. Only accept is their yes;
# read and open are done by the App and the update keeps waiting; anything else is the turn as any other.
AGREEMENT_ANSWER_SYSTEM = ("You read one exchange between a voice assistant and a person. The assistant can update itself "
                           "only if the person accepts its new license agreement. Reply with one word: what the "
                           "person's answer does. Only a clear, unconditional acceptance of the agreement, now, is "
                           "accept; if there is any doubt, it is not accept.")
AGREEMENT_ANSWER_NOTE = ("The assistant said: «{asked}»\nThe person answered: «{said}»\nWhat does the person's answer do? "
                         "accept = they clearly accept the license agreement, now; read = they want it read to them; "
                         "open = they want it opened or shown to them; no = they refuse it; later = they leave it for "
                         "another time; maybe = they are not sure or do not decide; ask = they ask something; other = "
                         "anything else: a yes or an okay to a question that offered more than accepting it (it does not "
                         "say which), a condition, or leaving the choice to the assistant.")
AGREEMENT_ANSWER_KINDS = {"accept": "yes", "read": "read", "open": "open", "no": "no", "later": "other",
                          "maybe": "other", "ask": "other", "other": "other"}
AGREEMENT_ANSWER_GRAMMAR = "root ::= " + " | ".join(f'"{kind}"' for kind in AGREEMENT_ANSWER_KINDS)
# AUT2, held-out (tmp\AUT2\heldout, 4B on CPU, same bodies): the kinds alone read a bare «sí» or «ok» to «¿te lo leo, lo abro
# o lo aceptas?» as accept, 2 of 20 no-acceptances (and 5 of 28 in a second held-out written after this was chosen). Five
# rewordings of that one question kept 1 to 3 (an own kind for a bare yes, BAXY's words described instead of quoted, a second
# question on their words alone…). What removed them is a second closed question, asked only when the first read accept,
# on that same exchange: whether their answer says they accept it. First held-out: accepted without it 2 → 0 of 20,
# accepted when they did 20 → 20 of 20, read/open 7 of 7, own controls 6 of 6 (a bare «sí» to «¿Lo aceptas?» alone is
# accepting); second held-out: 5 → 0 of 28 and 20 of 20.
AGREEMENT_SAYS_SYSTEM = "You read one exchange between a voice assistant and a person. Reply with one word: yes or no."
AGREEMENT_SAYS_NOTE = ("The assistant said: «{asked}»\nThe person answered: «{said}»\nDoes the person's answer say that they "
                       "accept the license agreement? yes = their words say they accept it or agree to it (as «acepto», "
                       "«lo acepto», «I accept», «I agree»), or they answer yes to a question that asked only whether they "
                       "accept it; no = their words do not say it: a bare yes, okay or sure after a question that also "
                       "offered to read it or open it does not say which.")
AGREEMENT_SAYS_GRAMMAR = 'root ::= "yes" | "no"'
# The model's own confirm_pending yes with something waiting, when the question above did not read their words as a yes:
# nothing ran and it still waits (the model may answer what they said and ask again, or do what they asked instead).
NOT_THEIR_YES = json.dumps({"status": "rejected", "error": "not_their_yes",
                            "reason": "their last words are not a yes to the call that waits: nothing ran and it still "
                                      "waits for their answer",
                            "next": "answer what they said; if it still fits, ask them again in one short sentence "
                                    "whether to do it"}, ensure_ascii=False)
NOT_THEIR_YES_REFUSED = "no se ejecutó: lo que dijo no es un sí"
# GUA10 (RVT10 B1; invariant 4, the confirmation is tied to the exact invocation): a waiting press that cannot be undone
# (the App says so: pendingConfirmation «cannotBeUndone», the kernel's RiskPolicy.CannotBeUndone of that very call) runs
# on the person's yes only when it reaches that very press. Measured (GUA9, Normal fiel): the 4B chose «No guardar»
# unasked a turn after the close and asked «¿No guardas el documento de Word?»; «Sí, guárdalo» was read as the yes and
# the work was lost.
# GUA10C (RVT18 B1): GUA10 let a bare yes count when BAXY's last words named the label as written. Not enough: asked
# again after a yes set aside, the 4B said «Entendido, ¿quieres que pulse «Don't Save» para guardar tus cambios?», and
# «yes» pressed «Don't Save» (med\hc, 1 of 24); the label inside a negation («¿No pulso «No guardar»?»), beside another
# question («No pulsé «No guardar». ¿Lo guardo?») or beside another button without quotes reads the same by form. A
# second closed question with the press typed beside the exchange (RVT18's (a)) read 8 of 12 such exchanges as asking for
# the press (sonda_pulsacion, 4B, 9281). So, by voice, what cannot be undone runs only on their saying its label itself
# («No guardar», «Don't Save»), read as a yes by the closed question too; a bare yes no longer reaches it. A tap on the
# card's yes, which shows that very button, is as before. By form only: their words against the label, the quotes and
# the marks around them folded, the comma inside kept («No, guardar» is not «No guardar»).
UNNAMED_YES = {
    "unnamed": "your question did not name «{label}» as written",
    "others": "your question also named «{other}», another button of the same dialog",
    "label": "their answer was not «{label}» itself",
    "button": "their answer is «{other}», another button of the same dialog",
}
NOT_NAMED_YES = ("their answer is not a yes to this press: {what}, and a yes counts for it only {how}; {why}. Nothing "
                 "ran and it still waits")
# GUA10, measured (descartes queridos HB, 4B): «ciérralo sin guardar» → «Cancelar» held → «¿Lo cierras sin guardar?» →
# «Sí, dale» pressed «Cancelar» (9 of 24; base 0) and BAXY said «Lo cerré». A button of the application's own dialog the
# App says is waiting (turn.decide «dialog»: WaitingDialog, typed) decides what becomes of the work too: its yes also
# needs a question that names it (a yes with more words to «Cancelar» or «Guardar» loses nothing).
NAMED_YES_WHAT = {"undone": ("it cannot be undone", "when they say «{label}» itself (a yes alone is not enough)"),
                  "dialog": ("it answers the application's own dialog, which decides what becomes of the work",
                             "to a question that names «{label}» as written")}
# Measured (GUA10, held-out HA-04/HA-08): read after the turn's tools closed (the press still waits), «answer what they
# said» let the 4B say «La alarma está puesta» for the alarm asked beside the yes, with none set (4 of 15). Only the fact
# and the question.
NOT_NAMED_YES_NEXT = {
    "undone": ("nothing else ran with this answer; «{label}» was not pressed and its dialog is still open, waiting; "
               "if it still fits, ask them again in one short sentence whether to press it"),
    "dialog": ("nothing else ran with this answer; ask them again in one short sentence that names «{label}» as "
               "written and says what pressing it does"),
}
# SEG9 (VIVO12 s3; banco SEG9, base 6 of 10): «cancela» → «¿Lo cancelas?» → «sí» set aside, and the next above asked for a
# question «that says what pressing it does» while what the Cancel does was only in DIALOG_NOTE two turns back: «¿Presionas
# Cancelar para cerrar sin guardar?». The fact (DIALOG_CANCEL's, GUAR2) goes with it, for the Cancel the close's own receipt
# named (dialog.cancel) of the dialog the App says is waiting in that window.
NOT_NAMED_YES_CANCEL = "; «{label}» cancels the close"
# GUA10: the same fact, told with their words in place of the waiting call's usual note (Mind._pending_note), while the
# turn's tools are still open; what else their words ask is the model's to do as always.
UNNAMED_YES_NOTE = ("[Espera el sí de la persona: {wire} {shown}. Lo que acaba de decir no vale como sí a esa pulsación: "
                    "{what} y {why}. No se pulsó nada y sigue esperando; {how}.]")
UNNAMED_YES_WHAT_ES = {"undone": "no se puede deshacer", "dialog": "contesta al propio cuadro de la aplicación"}
# GUAR6: facts only. GUA10C had it tell the model to ask the person to say the label; GUAR5 saw the 4B turn that into
# «debes decir exactamente «Don't Save»» (saying it discards) and into «Guardó el documento y cerró Word».
UNNAMED_YES_HOW_ES = {"undone": "«{label}» no se pulsó y el cuadro de la aplicación sigue abierto, esperando",
                      "dialog": "«{label}» no se pulsó y el cuadro de la aplicación sigue abierto, esperando"}
UNNAMED_YES_ES = {
    "unnamed": "tu pregunta no nombró «{label}» tal cual",
    "others": "tu pregunta nombró también «{other}», otro botón del mismo cuadro",
    "label": "su respuesta no fue «{label}» tal cual",
    "button": "su respuesta es «{other}», otro botón del mismo cuadro",
}
NOT_NAMED_YES_REFUSED = "no se ejecutó: el sí no fue a una pregunta que nombrara «{label}»"
NOT_LABEL_SAID_REFUSED = "no se ejecutó: la persona no dijo «{label}»"
# What a label or an answer is made of, by form: the words, with the apostrophe of «Don't» in one shape. RVT18 B2: its
# own name; as a second _WORDS it took the module's, and _asked_about read «qué es el iPhone 15» as about «15».
_LABEL_WORDS = re.compile(r"[\w']+")
# GUA10C: what may wrap their saying a label, and goes before comparing it (CLOSED_WRAPPING's marks).
_SAID_WRAPPING = " \t\r\n\"'`*«»“”‘’.,;:!?¡¿…"
# Layer 2 (system_one.py): the model doubted and the decision model read the request otherwise.
# Pregunta-eco (noche 2026-10-27): 34 of the 65 echoes in the stored runs, 22 of them with the decision model's choice
# the tool expected; it reads again with its tools as after layer 0 (REREAD_NOTE).
DOUBT_OTHER_NOTE = ("[Nota interna, no la escribió la persona: no estás seguro de haber entendido qué quiere; ibas a "
                    "usar {call}, pero también podría ser {other}. Nada se hizo todavía. Vuelve a leer lo que dijo: si "
                    "pide una de las dos y no cabe otra lectura, hazla; si caben las dos, pregúntale en una frase corta "
                    "cuál quiere.]")
# C16 (auditoría de la noche): layer 2's question as before pregunta-eco, for a call the kernel would run unasked
# (Mind._unasked): read again, the same call would run, and nobody asked.
DOUBT_OTHER_ASK_NOTE = ("[Nota interna, no la escribió la persona: no estás seguro de haber entendido qué quiere; ibas "
                        "a usar {call}, pero también podría ser {other}. " + ASK_ONLY)
# Al máximo 4.2 (SAGE-Agent): one question per misunderstanding. The person's words right after a doubt question (the
# notes start alike) or an ask_user answer it, and layer 0 does not hold them again: it asked in a loop, with no limit.
# They still go to layer 2 (the decision model and «corrige», with its safeguards).
DOUBT_ASKED = DOUBT_NOTE[:DOUBT_NOTE.index("{call}")]
# P2.43: in Bypass the catalog cannot say whether a call confirms by its arguments (a click on «Enviar» does in normal
# mode, one on «Siguiente» does not), so a doubt that would read again goes to the App as the action with «unsure»
# (_held). The App never runs it: it answers the observation held «would_run_unasked» when the kernel would run that
# exact invocation now without the «sí» normal mode asks for it (the doubt then asks, DOUBT_NOTE), or held HELD_UNSURE
# otherwise (it reads again, REREAD_NOTE); P2.43b: a held outcome it does not know asks too. The mind reads only that
# typed outcome, never the call's words.
UNSURE = object()
HELD_UNSURE = "unsure"
# P2.43b: the reading again after a held doubt may choose another invocation (a click on «Siguiente» weighed, one on
# «Enviar» chosen in doubt on reading again). A reading still under either layer's threshold goes to the App «unsure»
# too when its key (operation and canonical arguments) was not weighed in this turn, at most this many weighings a
# turn; past them its doubt asks, so it never loops and never runs unweighed. The same invocation, weighed, runs.
UNSURE_WEIGHS = 2
# Uso en la feria (2026-10-27): in the noise a short greeting came out in another language or as a word nobody said, and
# the model answered it as said. How sure the ear was of each word (voice.Heard, Parakeet's per-token probabilities)
# reaches the model beside the clock as a fact, as the pending «sí» does: the model decides, in its own words, whether to
# ask the person to say it again.
UNSURE_NOTE = ("[Nota interna, no la escribió la persona: habló por voz y el oído no está seguro de haber oído bien "
               "estas palabras: {words}.]")
# Menos preguntas (2026-10-25): layer 2 asks once too. The answer to its own question went to layer 2 again, which asked
# again at each answer while the decision model read it otherwise, with no limit; that answer may still be corrected.
DOUBT_OTHER_ASKED = DOUBT_OTHER_NOTE[DOUBT_OTHER_NOTE.index("{call}") + len("{call}"):DOUBT_OTHER_NOTE.index("{other}")]
# Layer 2 «corrige» (BAXY_S1_CORRECT=1): when the decision model chose another tool and it is one of these risks, the
# model fills that tool's arguments (LlmServer.fill_call) instead of asking. Simulated on the 156 held-out real requests
# (2026-10-22): right 140 → 148, wrong actions run 10 → 3; forced arguments where Qwen had chosen otherwise 14/15. Any
# other risk still asks: the core authorizes, and a riskier tool it would run unasked is never put in the model's mouth
# (below: what it confirms). Al máximo 5.1: nor
# one with an effect of the catalog (keys, clicks or commands to a window that may be the person's; what the model wrote
# sent out of the PC; a radio, a network, a pairing, airplane or display mode changed), whatever its risk: a call the
# model did not choose never lands there. A catalog without the field (the measurement catalogs saved before it)
# corrects by risk alone, as before.
# Al máximo, System One 3: also the risks the kernel always confirms in normal mode (RiskPolicy.Evaluate: work_loss and
# installation and recoverable_delete are Irreversible there), because its confirmation names the exact action and
# replaces the vague question (P215 «desinstala el Worms»: Laya read game_uninstall_named at 0.91 and BAXY asked what to
# do). Not external_communication: normal mode confirms only four of its operations. Not system.power, which the kernel
# runs unasked or not by its action (RiskPolicy.EndsTheSession: this catalog cannot say which), and none of them in Bypass,
# which runs them unasked too (nothing asks there since the owner's decision of 2026-11-02, repeated 2026-11-07); a mode
# that cannot be read counts as Bypass. With _founded and the effects rule, as for the rest.
CONFIRMED_RISKS = ("work_loss", "installation", "recoverable_delete")
CORRECTABLE_RISKS = ("read_only", "low_reversible", *CONFIRMED_RISKS)
UNCONFIRMED_OPERATIONS = ("system.power",)


def _bypass() -> bool:
    """Whether the kernel's confirmation mode is Bypass, as ConfirmationModeStore reads it: the file «confirmation-mode»
    of the data root (BAXY_DATA_DIR, or %LOCALAPPDATA%\\BAXY\\1), «bypass» or «all»; no file or another word is normal.
    Read at each correction, as the engine reads it at each invocation: the switch can change between turns."""
    root = os.environ.get("BAXY_DATA_DIR", "").strip() or str(Path(os.environ.get("LOCALAPPDATA", ".")) / "BAXY" / "1")
    try:
        word = (Path(root) / "confirmation-mode").read_text(encoding="utf-8-sig").strip().lower()
    except FileNotFoundError:
        return False
    except (OSError, UnicodeDecodeError):
        return True  # unreadable: «corrige» puts no confirmed risk in the model's mouth
    return word in ("bypass", "all")


# System One as the benches certified it (phase 0): ask under 0.4 of confidence (layer 0), consult the decision model
# under 0.6 (layer 2), and let it correct a harmless call («corrige»). Entrega 1.1.0 (2026-10-25): scripts/run_renew.cmd
# set them, so BAXY installed and opened from the Start menu decided without System One; now they are the mind's own.
# A variable still sets its value for a bench's arm (empty or 0 turns that layer off), and the owner's switch
# %LOCALAPPDATA%\BAXY\renew\system_one.off (scripts\system_one.cmd off) turns all three off. The App gives no decision
# model (uso-116, MindRuntimeDiscovery): layer 2 runs only where a launcher or a bench gives BAXY_S1_GGUF.
SYSTEM_ONE = {"BAXY_S1_DOUBT": "0.4", "BAXY_S1_VETO": "0.6", "BAXY_S1_CORRECT": "1"}


def system_one_off() -> bool:
    """Whether the owner switched System One off (scripts/system_one.cmd off)."""
    return (Path(os.environ.get("LOCALAPPDATA", ".")) / "BAXY" / "renew" / "system_one.off").exists()


def _system_one(name: str) -> str:
    """A System One setting: the environment's when the variable is there, else its default (SYSTEM_ONE), none with
    the owner's switch off."""
    value = os.environ.get(name)
    if value is None:
        return "" if system_one_off() else SYSTEM_ONE.get(name, "")
    return value.strip()


def _threshold(name: str) -> float:
    """A System One threshold (BAXY_S1_DOUBT, BAXY_S1_VETO), _system_one's; 0 turns that
    layer off."""
    try:
        return max(0.0, min(1.0, float(_system_one(name) or 0)))
    except ValueError:
        return 0.0


NOT_RUN = json.dumps({"status": "not_run", "reason": "the turn ended before this call ran"})
# RUT7: what the model reads as the result of its own baxy.routines call (it opens the guide; _result), and how long the
# guide waits for an answer before it is dropped with nothing saved (seconds).
GUIDE_OPENED = json.dumps({"status": "completed", "observed": {"guide": "opened", "saved": False}})
GUIDE_SILENCE_S = 300.0
GUIDE_ASKS_AGAIN = "ask_again"   # RUTP1: _guide_read for doubtful words that would fill the routine
GUIDE_YES_AGAIN = "ask_again_yes"   # RUTP3: the same for a doubtful «sí» that fills nothing (it answered nothing)
# Review 2026-10-22: a call queued behind one that did not complete was chosen on what that one would have done (app_open
# failed and input_text_type then typed into the person's own window): it is not run, and the model decides again.
NOT_RUN_AFTER = json.dumps({"status": "not_run", "reason": "the call before it in this turn did not complete"})
# I12 (R4's review of I9, B1): a key queued behind a held typing («escribe hola y pulsa enter») said only that, with no
# «delivered»: a typing or a key that did not run says nothing reached a window, as the first one (I9), and as Anthropic's
# computer use tool answers every later action of a batch («Not executed: an earlier computer action in this turn failed»).
NOT_RUN_AFTER_KEYS = json.dumps({"status": "not_run", "delivered": False,
                                 "reason": NOT_DELIVERED + "the call before it in this turn did not complete"})


def _status(observation: str) -> str | None:
    """The status a result says it ended with, or None when it is no JSON object."""
    try:
        facts = json.loads(observation)
    except (TypeError, ValueError):
        return None
    return str(facts.get("status")) if isinstance(facts, dict) else None


def _not_run_after(call: dict[str, Any]) -> str:
    """The result of a call queued behind one that did not complete."""
    return NOT_RUN_AFTER_KEYS if call.get("wire") in WRITES_TO_FRONT else NOT_RUN_AFTER
# A call the App was already running when its turn ended: it may have run, and nothing says what it did (audit
# 2026-10-15: the model read «not run» for a call the core had executed).
NO_RESULT = json.dumps({"status": "unknown", "reason": "no result came back for this call: it may have run or not"})
NO_RESULT_RAN = "sin resultado: pudo o no ocurrir"  # the same, among the session's calls (8.1)
# A question of the model's the person saw and did not answer before the turn ended.
ASKED = json.dumps({"status": "asked", "reason": "the person saw the question; their answer, if it comes, is their "
                                                 "next message"})

# The operation the App reads as «the person answered the pending confirmation» (the kernel's challenge): the App sends
# the exact invocation the kernel challenged again with its token, or drops it.
CONFIRM_OPERATION = "confirmation.answer"
# Renew al máximo (F005 of the notebook's falsehood bench, 2026-10-22): «¿ya lo subiste?» was answered with
# confirm_pending approve:true (answer yes today) and nothing waiting for a «sí»; with a confirmation pending it would
# have approved what nobody approved. Without one, the call never reaches the App: its result says so and the model answers in words.
# F010 (int3, 2026-10-22): «nothing waiting» read as «already done» («la borré sin pedirte permiso» after a delete that
# had failed); the result says this call did nothing and that only earlier results tell what was done.
NOTHING_PENDING = json.dumps({"status": "failed", "error": "nothing_pending",
                              "reason": "no action is waiting for the person's confirmation, and this call did nothing; "
                                        "whether anything was done is only what the earlier results of this "
                                        "conversation say"})
# uso-90: confirm_pending in the turn where a call was just held for the person's «sí»: the person has not been asked
# yet, and what they said before the call was held is not their answer to it (invariant 4: the «sí» is the person's,
# to this exact call). The model asks them; their answer comes with their next words.
NOT_ASKED_YET = json.dumps({"status": "failed", "error": "person_not_asked_yet",
                            "reason": "the call that waits for the person's «sí» was held in this turn and they have not "
                                      "been asked yet; what they said before it was held is not their answer to it, and "
                                      "this call did nothing: ask them now whether to do it; their answer comes with "
                                      "their next words"}, ensure_ascii=False)
# Auditoría de confirmaciones (2026-10-23): a question that ended unanswered (its time ran out, or a later line of
# BAXY's left it behind) is not «nothing was asked» (audit 2026-10-15, App 3, lost since F005): the App says which call
# it was with the person's next words, and their «sí» reads how it ended and that asking again is calling it again.
ENDED = {"expired": ("confirmation_expired", "the time to answer ran out"),
         "dropped": ("confirmation_dropped", "something else was said after the question, so it no longer stood")}


def ended_result(ended: dict[str, Any], wire_of: Callable[[str], str] = plain) -> str:
    """What confirm_pending reads when the call the person may think they answer ended without an answer; ``wire_of``:
    the catalog's wire name of an operation (Wires.name)."""
    error, reason = ENDED.get(str(ended.get("ended")), ENDED["dropped"])
    wire = wire_of(str(ended["operation"]))
    # A call the kernel challenged again after it had started (reconciliationRequired) may have had its effect.
    uncertain = ended.get("effectUncertain") is True
    told: dict[str, Any] = {"status": "failed", "error": error, "operation": ended["operation"]}
    if uncertain:
        told["effectUncertain"] = True
    told["reason"] = f"{reason}: {wire} {'may have started before it was asked' if uncertain else 'did not run'}"
    told["next"] = f"to do it now, call {wire} again: the person will be asked again"
    return json.dumps(told)

# Prefijo c3, S4 (T6 of BRIEF_FT_C3): a boolean had no answer for words that settle nothing; «sí pero el otro» and «sí
# no» were approve:true in conf-int7. «unclear» leaves the call waiting and the model asks again (the App, Unclear). The
# examples are none of the 29 answers of the confirmation mini bench (renew_v4\mini), which measures this.
CONFIRM = {
    "type": "function",
    "function": {
        "name": "confirm_pending",
        "description": (
            "Give the person's answer to the confirmation you asked them for (an action that needed their «sí»). "
            "Use when: you asked «¿Lo borro?» and they answered: answer yes for a plain yes («sí, dale»), no for a "
            "plain no («no, déjalo»), unclear when their words do not settle it («sí, pero el de ayer», «no estoy "
            "seguro», «espérate un poco», or they talk about something else, «¿y ese cuál era?»): the action keeps "
            "waiting, neither run nor cancelled, and you ask again. "
            "Do not use when: nothing is waiting for confirmation, or they asked for something new instead."
        ),
        "parameters": {"type": "object", "properties": {"answer": {"type": "string", "enum": ["yes", "no", "unclear"]}},
                       "required": ["answer"]},
    },
}

ASK_USER = {
    "type": "function",
    "function": {
        "name": "ask_user",
        "description": (
            "Ask the person ONE short question, in their language, when a value an action needs is missing or the "
            "request could mean two different actions. Use when: «pon una alarma» (no time), «mándale un mensaje» "
            "(no recipient or text). Do not use when: the request is complete, to chat, or when no tool can do what is "
            "asked (ordering food or a taxi, calls, payments, bookings): then say in one sentence that you don't do "
            "that; asking for an address or a number will not make it possible."
        ),
        "parameters": {"type": "object", "properties": {"question": {"type": "string"}}, "required": ["question"]},
    },
}

# Feria 2026-10-27: sums done from memory went wrong (12 for two plus two, a digit misheard) and an 18-digit square root
# went to the Calculator, which takes none. The model writes the expression it understood; the mind computes it
# (arithmetic.evaluate, no App call) and its value, or why there is none, is the call's result.
CALCULATE = {
    "type": "function",
    "function": {
        "name": "calculate",
        "description": (
            "Compute arithmetic exactly, to answer the person yourself: a sum, a product, a division, a percentage, a "
            "power, a root or a logarithm. Write the expression you understood with digits and symbols only: + - * / "
            "^ ( ), sqrt(), cbrt(), log10() and ln(), % as a hundredth (p% of n is p% * n), decimals with a point (a "
            "decimal comma becomes a point) and no thousands separators. Do not use when: they ask to do it in the "
            "Calculator app, or ask the open Calculator for an operation (calculator_expression_evaluate); a "
            "conversion or a price needs a rate you were not given, such as an exchange rate (web_search). A question "
            "for the number («¿cuánto es…?») is yours even with the Calculator open, and so is what it cannot type (a "
            "root, a percentage)."
        ),
        "parameters": {"type": "object", "properties": {"expression": {"type": "string"}},
                       "required": ["expression"]},
    },
}
CALCULATIONS = 4  # a turn's calculations; the next decision after the last is in words
# Feria 2026-10-27: office_document_create takes the whole body in one call; at 512 tokens a story was cut mid-call. A
# cap, not a length: a short answer still ends at its own end. Measured on the notebook (NB-L): ~36 tokens/s, ~2 tokens
# a word; 768 is ~21 s, inside the App's 30 s for a decision (TurnRequestTimeout) with room for the prefix.
DECISION_TOKENS = 768
# DIAX18 (CASX1 caso 23: «un documento de 500 palabras» never came out): a call that reaches DECISION_TOKENS is cut, its
# JSON ends mid-sentence, and the kernel's receipt blamed its arguments («not an argument of this tool»), so the model
# wrote the same call again and was cut again (139 s, no document). A decision cut there while it writes a call is asked
# again once with this budget, and only then: a decision that ends before DECISION_TOKENS is asked as it always was. A
# cap, not a length (OpenAI «max_tokens»; llama.cpp server README «n_predict»): the context's cells are taken at load
# (-c), so a larger cap costs time while it writes, not memory. ~2 tokens a word: about 1,500 words fit in one call.
LONG_CALL_TOKENS = 3072
# What the model reads for a call cut at its token cap: nothing ran, the reason is the call's length, not its arguments.
CUT_CALL = ("this call was cut where one answer ends ({tokens} tokens) before its arguments were complete, so nothing "
            "ran; the arguments written were not wrong. A call this long does not fit: write it again with less in it")
# P0.10 (noche 27-10, NB-R1-X5 on the notebook's trace): the mind trusted the kernel's 8 KiB per result, but a process
# list, a console's output or an OCR reach 48,000 characters, and some turn.continue re-read 10-12k tokens (>2000 tokens
# in 0.7 % of the results, p50 3.8 s each). One result takes at most the room the history leaves for it beside the reply.
RESULT_TOKENS = TURN_ROOM_TOKENS - DECISION_TOKENS
CALCULATED_FIRST = json.dumps({"status": "not_run", "reason": "written before the calculation's value; call it again "
                                                              "with that value if it is still needed"})
# Uso real 2026-11-02: «¿cuánto son 450 mil pesos chilenos en pesos colombianos?» was computed as 450000 * 0.0038, a rate
# the model made up (the real one was about 4.3), and «unos 1.710» was told as fact. Aid «unsourced_number»: a
# calculation's value says which numbers of its expression neither the session's messages nor a tool's result gave.
UNSOURCED_NOTE = ("\n[Ayuda: {numbers} de esta expresión no {said} la persona en esta conversación ni {came} de ningún "
                  "resultado de herramienta. Si alguno es una tasa, un precio o una cotización que cambia con los días, "
                  "ese valor no es un cálculo hasta que se tenga la cifra real: web_search la trae (next: web_search "
                  "con la tasa o el precio de hoy como consulta, y volver a calcular con lo que diga). Si es un factor "
                  "fijo de una unidad, el valor vale.]")
# Encargo A2 (HP3 «abre la calculadora y dime cuánto son 50.000 pesos en dólares»): told only which numbers nobody gave,
# the model still told the value or asked the person for the rate (base: 2 of 5 told it, 3 asked, none searched). The
# note now also says what such a number may be and where the one that changes is looked up (its next, as a tool receipt
# gives one: «Tool Receipts», arXiv 2603.10060; a search to ground a figure the model cannot know: ReAct, arXiv
# 2210.03629, Toolformer, arXiv 2302.04761). Whether this number changes is the model's to say: a fixed factor is not
# looked up.
# A number as a text writes it: «450.000» and «1,5» (Chile), «1,234.5» (a result), with its magnitude in words after it.
_GIVEN_NUMBER = re.compile(r"(?<![\w.,])(\d+(?:[.,]\d+)*)(?:\s*(mil millones|millones|millon|mil|billones|billon|"
                           r"thousand|million|billion)\b)?")
_MAGNITUDES = {"mil": 10 ** 3, "thousand": 10 ** 3, "millon": 10 ** 6, "millones": 10 ** 6, "million": 10 ** 6,
               "mil millones": 10 ** 9, "billion": 10 ** 9, "billon": 10 ** 12, "billones": 10 ** 12}


def _given_values(text: str) -> set[Decimal]:
    """Every value a number in a text can be: its separators all of thousands, or its last one a decimal point, times
    the magnitude said after it; a percentage is its hundredth too, and 100 is then given."""
    values: set[Decimal] = set()
    folded = _fold(text)
    for match in _GIVEN_NUMBER.finditer(folded):
        digits, magnitude = match.group(1), _MAGNITUDES.get(match.group(2) or "", 1)
        head, separator, tail = digits.replace(",", ".").rpartition(".")
        readings = {digits.replace(".", "").replace(",", "")} | ({head.replace(".", "") + "." + tail} if separator else set())
        for reading in readings:
            value = Decimal(reading) * magnitude
            values.add(value)
            if re.match(r"\s*(?:%|por ?ciento|percent)", folded[match.end():]):
                values.update({value / 100, Decimal(100)})
    return values


def _unsourced(expression: str, messages: list[dict[str, Any]]) -> list[str]:
    """The numbers of a calculation's expression that no message of the session gave: neither the person's words and
    the mind's notes (as digits, with their thousands, or as words) nor a tool's result (its aid notes left out). 0 and
    1 carry no magnitude of their own and are never told."""
    given = [str(m.get("content") or "") for m in messages if m.get("role") in ("user", "tool")]
    text = "\n".join(line for content in given for line in content.splitlines() if not line.startswith(_t("[Ayuda:")))
    values, words = _given_values(text), _words(text)
    told: list[str] = []
    for token in re.findall(r"\d+(?:[.,]\d+)?", expression):
        value = Decimal(token.replace(",", "."))
        if value in (0, 1) or value in values or token in told:
            continue
        if value == value.to_integral_value() and value < 10 ** 12:
            said = _fold(cardinal(int(value)))
            forms = {said, re.sub(r"uno$", "un", said), re.sub(r"uno$", "una", said), said.replace("ientos", "ientas")}
            if value < 1000:
                forms.add(cardinal_en(int(value)))
            if any(f" {form} " in words for form in forms):
                continue
        told.append(token)
    return told


def _display_value(observation: str) -> str:
    """The value the Calculator's result shows (observed.value), or empty."""
    try:
        facts = json.JSONDecoder().raw_decode(str(observation or "").lstrip())[0]
        return str((facts.get("observed") or {}).get("value") or "")
    except (json.JSONDecodeError, AttributeError):
        return ""


def _unsourced_entry(expression: str, messages: list[dict[str, Any]], value: str) -> dict[str, Any]:
    """What the check of the answer needs of a calculation with numbers nobody gave: those numbers and its value as a
    plain number (the Calculator's display writes «55,55», evaluate's result «≈ 55.55»), or none."""
    shown = re.search(r"\d+(?:[.,]\d+)?", value.replace(" ", "").replace(" ", ""))
    return {"numbers": _unsourced(expression, messages), "value": shown.group().replace(",", ".") if shown else None}


def unsourced_note(expression: str, messages: list[dict[str, Any]]) -> str:
    """Aid «unsourced_number»: the numbers of a computed expression nobody gave, as a fact; empty when every one was."""
    told = _unsourced(expression, messages)
    if not told:
        return ""
    many = len(told) > 1
    numbers = ", ".join(told[:-1]) + " y " + told[-1] if many else told[0]
    return UNSOURCED_NOTE.format(numbers=numbers, said=_t("los dijo") if many else _t("lo dijo"),
                                 came=_t("salieron") if many else _t("salió"))


# What the model sees of an argument schema: meaning only. Validation-only keywords stay with the kernel, which
# validates the exact schema anyway; contract constants (a const or a one-value enum) are not the model's to write and
# are added back when its call is handed to the App (measured 2026-10-15: −4k tokens of prefix; memory.save wrote 114
# output tokens, its constants among them).
_MEANING_KEYS = {"type", "properties", "required", "items", "enum", "description", "minimum", "maximum", "anyOf",
                 "oneOf", "default", "format"}


def _model_schema(schema: Any, constants: dict[str, Any] | None = None) -> Any:
    if not isinstance(schema, dict):
        return schema
    out: dict[str, Any] = {}
    for key, value in schema.items():
        if key not in _MEANING_KEYS:
            continue
        if key == "type" and isinstance(value, list):
            kinds = [kind for kind in value if kind != "null"]
            value = kinds[0] if len(kinds) == 1 else kinds
        if key == "properties" and isinstance(value, dict):
            props = {}
            for name, prop in value.items():
                if constants is not None and isinstance(prop, dict) and (
                        "const" in prop or (isinstance(prop.get("enum"), list) and len(prop["enum"]) == 1)):
                    constants[name] = prop["const"] if "const" in prop else prop["enum"][0]
                    continue
                props[name] = _model_schema(prop)
            value = props
        elif key == "items":
            value = _model_schema(value)
        elif key in {"anyOf", "oneOf"} and isinstance(value, list):
            value = [_model_schema(item) for item in value]
        out[key] = value
    if constants and isinstance(out.get("required"), list):
        out["required"] = [name for name in out["required"] if name not in constants]
    return out


def _nulls_back(schema: Any, raw: Any) -> Any:
    """``schema`` (what _model_schema made of the catalog's ``raw``) with "null" back in the type of each value the
    catalog lets be null. API1 (review RVAPI, H4-H5): a model by API reads the type as JSON Schema, and without null a
    required argument the catalog leaves null had no valid value (task.update's due on any change of a task with no
    date, memory.forget's selector for «forget everything», a plain click's consequence). Only for a server that renders
    no template (the translator, Mind._no_template): the 4B's llama-server builds its grammar from the list, and the 4B
    is shown its tools as before. A copy: ``schema`` is not changed."""
    if not isinstance(schema, dict) or not isinstance(raw, dict):
        return schema
    out = dict(schema)
    kind = raw.get("type")
    if isinstance(kind, list) and "null" in kind and "type" in schema:
        kinds = schema["type"] if isinstance(schema["type"], list) else [schema["type"]]
        if "null" not in kinds:
            out["type"] = [*kinds, "null"]
    if isinstance(schema.get("properties"), dict) and isinstance(raw.get("properties"), dict):
        out["properties"] = {name: _nulls_back(prop, raw["properties"].get(name))
                             for name, prop in schema["properties"].items()}
    if isinstance(schema.get("items"), dict):
        out["items"] = _nulls_back(schema["items"], raw.get("items"))
    for key in ("anyOf", "oneOf"):
        if isinstance(schema.get(key), list) and isinstance(raw.get(key), list) and len(schema[key]) == len(raw[key]):
            out[key] = [_nulls_back(item, given) for item, given in zip(schema[key], raw[key])]
    return out


def _as_written(messages: list[dict[str, Any]], nulls: bool = True) -> list[dict[str, Any]]:
    """Aid «calls_as_written» (w6-lat, 2026-10-23): the conversation's calls with each boolean argument as the model
    writes it. Under the call grammar llama-server makes from the tools' schemas the model writes «true» / «false»
    (JSON), and Qwen3.5's template writes a call's top-level value with Jinja's «| string», «True» / «False»: the request
    after a call stopped matching what the slot held at that value, and the hybrid model went back to its checkpoint 4
    tokens before the decision's end and re-read those tokens, the call and the result (CPU probe, b11609, ft c2e1:
    audio_mute {state: true} 54 → 23 tokens, app_open {foreground: true} 65 → 23; 52 of 278 calls of the practice e2e
    have one). Given as the text «true» / «false», the template writes it as it came; objects and lists it already writes
    with tojson, strings and numbers as given. Only the request changes: the conversation keeps its calls as they were.
    DIAX2 (casos del dueño 16-11, F11/F12): with ``nulls``, a top-level null as the text «null» too. The template wrote
    it as Python's «None», the model read its own call back so and wrote «None» in the calls after it, which
    llama-server reads as the text "None": on the owner's PC every click after the first null of the conversation was
    refused (invalid_arguments, 9 of 9), «No guardar» of Word's dialog and a favourite in the browser among them."""
    written: list[dict[str, Any]] = []
    for message in messages:
        calls = message.get("tool_calls") if message.get("role") == "assistant" else None
        if not calls:
            written.append(message)
            continue
        told = []
        for call in calls:
            function = call.get("function") or {}
            try:
                arguments = json.loads(function.get("arguments") or "{}")
            except (json.JSONDecodeError, TypeError):
                arguments = None
            if not isinstance(arguments, dict) or not any(
                    isinstance(v, bool) or nulls and v is None for v in arguments.values()):
                told.append(call)
                continue
            arguments = {k: ("true" if v else "false") if isinstance(v, bool) else "null" if nulls and v is None else v
                         for k, v in arguments.items()}
            told.append({**call, "function": {**function, "arguments": json.dumps(arguments, ensure_ascii=False)}})
        written.append({**message, "tool_calls": told})
    return written


# Palanca P2.6: Start menu entries no one opens as an application, by the shape of their (folded) name, never by an
# application's name: an uninstaller («Uninstall X», «Desinstalar X»; «X Uninstaller» is an application), help, a
# manual, documentation or a license, release notes, and a web page. They leave app_open's list of installed
# applications (67 of 600 names on the PC, ~1,7k characters of prefix); app_open still opens any of them by name.
_NOT_AN_APP = re.compile(
    r"\b(?:un-?install|desinstalar)(?!er)"
    r"|\b(?:help|ayuda|manuals?|faq|readme|documentation|documentacion|dokumentation|user guide|release notes"
    r"|what'?s new|que hay de nuevo|reference|website)\b"
    r"|\b(?:on the|en la) web\b|\(online\)|^licen[cs]e\b|\blicen[cs]e agreement\b")


def _env_float(name: str, default: float) -> float:
    try:
        return float(os.environ.get(name, default))
    except ValueError:
        return default


def _shown_privately(finding: dict) -> dict:
    """A private turn's row keeps a finding's rule and fact, never what was said. VYT2 (RVT15 A2.3): a fact that begins
    with the answer's own figure («8 GB» no está en los resultados…, VYT1) keeps the rest of it, not the figure."""
    return {"rule": finding["rule"], "fact": re.sub(r"^«[^»]*»", "«…»", str(finding["fact"]))}


class Mind:
    # Al máximo 9.4: the voice's look-ahead (Speech.foresee), given the last answer's text as it is written; None: the
    # last answer is not streamed.
    foresee: Any = None

    def __init__(self, server: LlmServer, trace: Path, system_one: SystemOne | None = None) -> None:
        self.server = server
        self.trace = trace
        self.system_one = system_one  # layer 2: the decision model beside Qwen (None: off)
        if system_one is not None:
            # Its server exiting and starting again is said in this trace (system_one.exited, system_one.restarted).
            system_one.on_event = lambda stage, **fields: self._log(stage, time.perf_counter(), None, **fields)
            system_one.until = lambda: self.server.deadline  # it answers within the request's budget, as every call
        self._judged: dict[str, Any] | None = None
        self._unread: list[dict[str, str]] = []  # the last decision's rivals whose names could not be read (P4)
        self.tools: list[dict[str, Any]] = []
        self.system = SYSTEM  # the person's system text: with the last catalog's groups (CAN_DO_AREAS)
        self.names: list[str] = []  # the installed applications and games of the last catalog.configure
        self.heard: list[str] = []  # the names the ear is biased towards (configure)
        # CALC4: the last catalog.configure brought no verified list of installed applications (a read that failed, or
        # none): what is installed is not known, and «said_app» judges every app_open by the words (Mind._unsaid_app).
        # Before any catalog.configure nothing is known of it either way, and nothing changes.
        self.apps_unverified = False
        self.wire_to_op: dict[str, str] = {}
        # Settings → Tools: the operations the person's profile keeps off, by the wire name each has with every tool; a
        # call the model makes to one anyway goes to the App by its operation, which refuses it as off (ToolProfile).
        self.withheld: dict[str, str] = {}
        self.wires = Wires([])  # the wire name the model sees for each operation of the last catalog, and back
        self._stubs: set[str] = set()  # the wire names shown as a stub, off in the profile (tool_on)
        self._shown: tuple[list[str], list[str]] = ([], [])  # the installed applications and games a tool's text lists
        self.risk: dict[str, str] = {}  # each tool's risk as the App sent it, by wire name (layer 2 «corrige»)
        self.effects: dict[str, list[str]] = {}  # each tool's effects as the App sent them (al máximo 5.1), by wire name
        # REPE1: whether making each tool's call again adds another effect, as the App sent it («addsOnRepeat»: true,
        # false or its conditions), by wire name; a tool the catalog said nothing of is not in it (_effect_done).
        self.adds: dict[str, Any] = {}
        # P2.41: the modes in which the kernel asks the person before each tool runs, whatever its arguments («normal»,
        # «bypass»: RiskPolicy.Evaluate, as the App sent them), by wire name (_unasked); None: the catalog did not say.
        self.confirms: dict[str, list[str] | None] = {}
        self._turn: dict[str, Any] | None = None
        self._beat: dict[str, Any] | None = None
        self._opened_places = ""  # the places of what a turn opened, for the next turn (opened_places_note)
        self.conversation: list[dict[str, Any]] = []
        self.trimmed_turns = 0
        # PRIV2: the words memory gave in this session, folded, for the privacy guards to compare (_keep_recalled), and
        # the names among them (_recalled_sent).
        self._recalled: set[str] = set()
        self._recalled_names: set[str] = set()
        # PRIV5 (RVS43 A2): the tool the App holds for a memory name, whose answer says what it was to (_their_answer_to).
        self._recalled_waits: str | None = None
        # The tools and the system prompt in tokens, as the server counted them at warm-up (0 before it).
        self.prefix_tokens = 0
        self._tokens: dict[str, int] = {}  # each turn's text in the conversation and its tokens (_turn_sizes)
        self.constants: dict[str, dict[str, Any]] = {}
        self.english: dict[str, str] = {}
        self.arguments: dict[str, dict[str, str]] = {}
        self._described = ""  # the harness language those texts were read for (_describe)
        self._describe()
        self.decide_temperature = _env_float("BAXY_RENEW_DECIDE_TEMPERATURE", 0.2)
        # MODX2: the model's card (model_card.py), read at warm-up from what its file declares; none until then.
        self.card = model_card.NONE
        self.seed = int(_env_float("BAXY_RENEW_SEED", 0))
        # PLAN_GENERAL C1: the long addresses results carried, by the short reference the model saw, and back.
        self._refs: dict[str, str] = {}
        self._ref_of: dict[str, str] = {}
        # The references made in the session (_refs keeps only those the conversation still shows, _prune_refs): a new
        # one takes the next number, never one still shown.
        self._ref_count = 0
        # Review 2026-10-22: the ids the mind writes itself (a confirmation's call, a call the server gave none, a
        # correction) count up for the whole session: from the conversation's length they repeated once it was trimmed.
        self._ids = 0
        self._ran: list[str] = []  # the session's last calls as «tool → how it ended» (8.1), and how many ran in all
        self._ran_ids: list[str | None] = []  # the id of each of those calls (None: not known), for the clock
        self._captures_kept = False  # whether a call waits for the «sí» at this turn's start (CAPTURE_GONE)
        self._ran_count = 0
        # Aid «answer_check»: every call of the session as (operation, completed, read_only), for the check of the final
        # answer; None when the session is not known whole (one kept before the aid).
        self._calls: list[tuple[str, bool, bool]] | None = []
        self._last_completed: tuple[str, str] | None = None  # RAN_LAST: the last completed result and its states
        # Aid «check_stale_state» (encargo 56): the session's last calls as the answer check reads a receipt, with only
        # the scalar fields of their result (its state, name, bytes, next): the conversation leaves their bodies out
        # once it is trimmed (uso real 03-11: context_shrunk, then «Ya está instalado» over a result that read «queued»).
        self._states: list[dict[str, Any]] = []
        self._card_now = ""  # PERF1: the profile that runs and the one chosen, while a start stands in (card_profile_now)
        # Review 2026-10-22: the voice thread logs here too (voice.speak, __main__.py): one row at a time.
        self._log_lock = threading.Lock()
        # A person's turn or a heartbeat reached the model in this process: the slot holds more than the prefix, and
        # the warm-up no longer keeps it on disk (al máximo V1).
        self._turned = False
        # The last read ahead gave way to a request (Yielded): its ``clock``, so the loop reads it again once nothing
        # waits (review of NB-R1-X4: the App's session.export after every turn); None when it did not.
        self.gave_way: bool | None = None
        self._prefill_rounds = 0  # of this history (PREFILL_ROUNDS)
        # MOD3: how this model writes a call, read from its template at the warm-up (_read_call_format).
        self.call_format: formats.CallFormat | None = formats.CALIBRATED
        # CLI3: the server renders no template (a translator to an API or to Ollama, call_format.NoTemplate): its calls go
        # as the model wrote them. Never set by a status of the factory's llama-server (review RVT4, C1).
        self._no_template = False
        # API1: each tool's arguments as the catalog sent them, by wire name, for _nulls_back.
        self._catalog_schemas: dict[str, Any] = {}
        self._notice_budget = NOTICE_SECONDS  # what a notice may take on this machine (_next)
        # Uso 104 (F41, a greeting at 9.2 s with its decision at 1.1 s and nothing in the trace for the rest): when the
        # request being answered reached the mind's reader, set by the loop; its turn.decide row says how long it took to
        # start deciding (before_ms: the queue, the count of the history), and how long the App had held it (app_ms).
        self.arrived: float | None = None
        self._ear_unsure: list[float] = []
        self.app_ms: int | None = None
        # ALR4: the interface's language as the App's turn.decide says it («lang»), set by the loop: the fixed sentence of
        # ring_answer is said in it when the person's words are both languages' («ok», «stop»).
        self.lang = "es"
        # RUT1: the person's routines as the App's turn.decide gives them (RoutinesHandler's store), set by the loop.
        self.routines: list[dict[str, Any]] = []
        # MEM8C (REV20 M-1, M-5): the records BAXY's memory keeps as the App's turn.decide says them («memoryRecords»,
        # none known after a change), set by the loop: only for the check, never in the prompt.
        self.memory_records: int | None = None
        # RUT7: the routine BAXY is making with the person, question by question (routine_guide.Guide), and when they
        # last answered: after GUIDE_SILENCE_S of nothing it is dropped and their words are a turn as any other.
        self._guide: routine_guide.Guide | None = None
        self._guide_at = 0.0
        # DIAX13 (the owner's F5): where the turn that opened the guide began and the guide's first words (those very
        # messages), and whether it ended unsaved in its own words: its exchange is folded at the next turn.
        self._guide_mark: tuple[dict[str, Any] | None, dict[str, Any]] | None = None
        self._guide_unsaved: dict[str, Any] | None = None
        # RUT11 (REV11 B-4): the person's words of the last turn, for «bórrala» (routine_guide.named_in).
        self._heard_last = ""
        # Al máximo, palanca 2 (early.py): while a decision is made early, its trace rows are held here (the thread that
        # makes it, and its rows) and written only if it is used; the voice thread's rows are written as always.
        self._holding: tuple[int, list[dict[str, Any]]] | None = None

    # ---- short references (PLAN_GENERAL C1) ----------------------------------------------------------------
    def _shorten(self, observation: str, compact: bool = False) -> tuple[str, dict[str, str]]:
        """The result with every address longer than LONG_REF_CHARS replaced by its short reference, and the
        references made for it (a known address keeps its reference). Text that is not JSON goes as it came.
        ``compact`` (aid «result_dedup»): written as compact as the App writes it, not with a space after each comma and
        colon (one token more per field)."""
        try:
            facts = json.loads(observation)
        except json.JSONDecodeError:
            return observation, {}
        made: dict[str, str] = {}

        def walk(value: Any) -> Any:
            if isinstance(value, dict):
                return {k: walk(v) for k, v in value.items()}
            if isinstance(value, list):
                return [walk(v) for v in value]
            if isinstance(value, str) and len(value) > LONG_REF_CHARS and value.startswith(("http://", "https://")):
                ref = self._ref_of.get(value)
                if ref is None:
                    self._ref_count = max(self._ref_count, len(self._refs)) + 1
                    ref = f"{REF_PREFIX}{self._ref_count}"
                    self._refs[ref], self._ref_of[value] = value, ref
                made[ref] = value
                return ref
            return value

        shortened = walk(facts)
        if not made:
            return observation, {}
        return json.dumps(shortened, ensure_ascii=False, separators=(",", ":") if compact else None), made

    def _expand(self, value: Any) -> Any:
        """A call's arguments with every short reference the model wrote put back as the address it stands for."""
        if isinstance(value, dict):
            return {k: self._expand(v) for k, v in value.items()}
        if isinstance(value, list):
            return [self._expand(v) for v in value]
        if isinstance(value, str) and REF_PREFIX in value:
            return _REF.sub(lambda m: self._refs.get(m.group(0), m.group(0)), value)
        return value

    def _new_id(self, kind: str) -> str:
        # A hyphen, never an underscore: an id written before the counter (confirm_12, call_5_0) is never repeated.
        self._ids += 1
        return f"{kind}-{self._ids}"

    # ---- catalog -------------------------------------------------------------------------------------------
    def _describe(self) -> None:
        """The tools' texts of the harness language in use (ING5): the ones written for the model, whose examples are
        Spanish, or with the harness in English the same texts with their examples in English."""
        language = harness_language.current()
        if language == self._described:
            return
        file = _ENGLISH_ONLY_FILE if language == harness_language.ENGLISH else _ENGLISH_FILE
        english = json.loads(file.read_text(encoding="utf-8")) if file.is_file() else {}
        self.english = english.get("tools") or {}
        self.arguments = english.get("arguments") or {}
        self._described = language

    def use_language(self, language: Any) -> bool:
        """ING5: the language everything the mind writes for the model is in, as the App's catalog.configure says it
        («lang»: the person's setting, never a reading of their words). A change starts the conversation anew: what
        was said and done in the other language is not read in this one, or its Spanish would be the last thing the
        model read. Whether it changed; a word that is neither language changes nothing."""
        if not harness_language.use(language if isinstance(language, str) else ""):
            return False
        self._describe()
        self.new_session()
        self._log("configure.language", time.perf_counter(), None, lang=harness_language.current())
        return True

    def _whole(self, cap: dict[str, Any], wires: "Wires",
               aids: dict[str, Any]) -> tuple[str, dict[str, Any], dict[str, Any]]:
        """One capability of the catalog as the model is shown it: its wire name, its tool and its constants."""
        apps, games = self._shown
        name = str(cap.get("name") or "")
        # Renew al máximo: the places stay in app_open's description too (P2.6 left them only in `place`; e2e E014
        # then opened msconfig for «abre la configuración de sonido», twice, on the notebook, 2026-10-22).
        description = wires.cite((self.english.get(name) or str(cap.get("description") or "")).replace(
            "{app_places}", APP_PLACES_TEXT))
        if name == "app.open" and apps:
            # INT36B: INT36A's sentence on a name outside this list (+50 tokens) is out again: it moved two rows that
            # are not about opening («borra esta conversación» renamed it 8 of 10, «bloquea las notificaciones» 10 of
            # 10, the 1.5.2 1 and 1); the aid «said_app» alone keeps H2 at 1 of 20 in Completo and 0 in Esencial.
            description += " Installed applications (use one of these names as appId): " + "; ".join(apps) + "."
        if name == "game.launch" and games:
            description += " The person's installed games: " + "; ".join(games) + "."
        for aid, sentence in DESCRIPTION_AIDS.get(name, ()):
            if _aid_on(aid):
                description = description.rstrip() + sentence
                aids.setdefault(aid, {})[name] = sentence.strip()
        raw = cap.get("argumentsSchema")
        constants: dict[str, Any] = {}
        schema = _model_schema(raw if isinstance(raw, dict) else {}, constants)
        schema["type"] = "object"
        schema.setdefault("properties", {})
        if name == "baxy.routines":
            # RUT7: the model's call only opens the guide; a routine's arguments are written by the guide
            # (routine_guide), never by the model.
            schema = {"type": "object", "properties": {}}
        # What one argument means, where the model fills it (a folder named by the person went missing from the
        # path when only the tool's text said it: own path set 3/8, with the meaning on the argument 6/8).
        for argument, meaning in (self.arguments.get(name) or {}).items():
            if isinstance(schema["properties"].get(argument), dict):
                schema["properties"][argument]["description"] = wires.cite(
                    meaning.replace("{app_places}", APP_PLACES_TEXT))
        wire = wires.name(name)
        self._catalog_schemas[wire] = raw if isinstance(raw, dict) and name != "baxy.routines" else {}
        if self._no_template:  # a tool built after the warm-up (tool_on, a new catalog) for the translator
            schema = _nulls_back(schema, self._catalog_schemas[wire])
        tool = {"type": "function", "function": {"name": wire, "description": description, "parameters": schema}}
        return wire, tool, constants

    @staticmethod
    def _weighed(cap: dict[str, Any]) -> tuple[str, list[str], list[str] | None]:
        """A capability's risk, its effects and the modes that confirm it, as the App sent them."""
        # P2.41b: a catalog without the field (an older App, a bench's --catalog), or with one that is not a list of
        # modes, is not one that confirms nothing: None (_unasked).
        modes = cap.get("confirms")
        return (str(cap.get("risk") or ""), [str(e) for e in cap.get("effects") or []],
                [mode.lower() for mode in modes]
                if isinstance(modes, list) and all(isinstance(mode, str) for mode in modes) else None)

    def tool_on(self, capability: dict[str, Any]) -> bool:
        """TPV7 (VIVO11, 11-11-2026: «sí» to a tool off in Esencial, and BAXY said «Nota creada» with no call): a tool
        the profile kept off, turned on with the person's «sí», is shown whole from the turn's next request on. Its
        stub had no arguments, so the model could only call it empty or say it was done. The whole tool takes the
        stub's own place: everything before it in the prompt stays as the server holds it, and only the stubs after
        it and the conversation are read again. The system text stays as it is until the App restarts the mind with
        the profile's catalog. Whether it was a stub of this catalog."""
        name = str(capability.get("name") or "")
        wire = self.wires.name(name) if name else ""
        at = next((i for i, tool in enumerate(self.tools) if tool["function"]["name"] == wire), None)
        if at is None or wire not in self._stubs:
            return False
        started = time.perf_counter()
        _, tool, constants = self._whole(capability, self.wires, {})
        grown = (len(self.server.tokenize(json.dumps(tool, ensure_ascii=False)))
                 - len(self.server.tokenize(json.dumps(self.tools[at], ensure_ascii=False))))
        self.tools[at] = tool
        self._stubs.discard(wire)
        self.withheld.pop(wire, None)
        self.wire_to_op[wire] = name
        self.risk[wire], self.effects[wire], self.confirms[wire] = self._weighed(capability)
        if "addsOnRepeat" in capability:
            self.adds[wire] = capability["addsOnRepeat"]
        if constants:
            self.constants[name] = constants
        if self.prefix_tokens:
            self.prefix_tokens += max(grown, 0)  # the room left for the conversation counts the tool it now carries
        self._log("configure.tool_on", started, None, operation=name, at=at, tools=len(self.tools), grown=grown)
        return True

    def configure(self, message: dict[str, Any]) -> int:
        self.use_language(message.get("lang"))
        self._catalog_schemas = {}  # API1: only this catalog's (review RVAPI2 A4)
        capabilities = list(message.get("capabilities") or [])
        # The person's own texts (Ajustes → Comportamiento) are the person's: the benches take the catalog kept here
        # from one machine to another, so it is kept without them and measures the factory texts.
        chosen = behavior.texts(message.get("behavior"))
        try:  # the exact catalog the App sent, for offline measurement of the presentation
            (self.trace.parent / "catalog.configure.json").write_text(
                json.dumps({key: value for key, value in message.items() if key not in ("behavior", "lang")},
                           ensure_ascii=False),
                encoding="utf-8")
        except OSError:
            pass
        apps = [str(n) for n in ((message.get("applicationCatalog") or {}).get("names") or [])
                if str(n).strip() and not _NOT_AN_APP.search(_fold(str(n)))]
        # CALC4 (LECTOR_CALC2 §3): only a read the core verified says what is installed (ApplicationCatalogSnapshot.
        # Verified, which the App always sends); one that failed comes as verified false and names [], and a later
        # verified one configures again.
        self.apps_unverified = (message.get("applicationCatalog") or {}).get("verified") is not True or not apps
        games = sorted({f'{e.get("name")} (appId {e.get("appId")}, {e.get("provider")})'
                        for e in ((message.get("gameCatalog") or {}).get("entries") or [])
                        if isinstance(e, dict) and e.get("name")})
        # The same names, for the ear's hotwords (voice.hear_names): what the model is shown is what it may hear.
        self.names = apps + sorted({str(e.get("name")) for e in ((message.get("gameCatalog") or {}).get("entries") or [])
                                    if isinstance(e, dict) and e.get("name")})
        # What the ear is biased towards: those, and the applications and services BAXY knows by name (aid
        # «ear_known_names»); self.names stays the installed ones, as «unopened_app» reads them.
        self.heard = list(dict.fromkeys(self.names + (KNOWN_APPLICATIONS if _aid_on("ear_known_names") else [])))
        tools, wire_to_op, risk, effects, confirms = [ASK_USER, CONFIRM, CALCULATE], {}, {}, {}, {}
        adds: dict[str, Any] = {}
        # PC-C72: no wire name is a proper prefix of another one (audio_volume ⊂ audio_volume_adjust made the 4B go on
        # writing the long one); the descriptions cite the names as they are shown.
        # Settings → Tools: the names withheld count too, so every tool keeps the wire name it has with them all.
        # Each withheld entry is its name, or {name, title} from the App (its title in English, operation-labels «en»).
        titled = [(str(item.get("name") or ""), str(item.get("title") or "")) if isinstance(item, dict) else (str(item), "")
                  for item in message.get("withheld") or []]
        withheld = [name for name, _ in titled if name]
        # ESE6: one whose call the App holds with its arguments comes whole beside its title (HELD_STUB).
        held_whole = {str(item.get("name") or ""): item["whole"] for item in message.get("withheld") or []
                      if isinstance(item, dict) and isinstance(item.get("whole"), dict)}
        wires = Wires([*(str(cap.get("name") or "") for cap in capabilities), *withheld],
                      fixed=[tool["function"]["name"] for tool in tools])
        # Auditoría de la mente (w8): the constants of this catalog only; one a tool had in an earlier catalog was still
        # added to its calls.
        constants_of: dict[str, dict[str, Any]] = {}
        aids: dict[str, Any] = {}
        self._shown = (apps, games)
        for cap in capabilities:
            wire, tool, constants = self._whole(cap, wires, aids)
            tools.append(tool)
            name = wire_to_op[wire] = str(cap.get("name") or "")
            if constants:
                constants_of[name] = constants
            risk[wire], effects[wire], confirms[wire] = self._weighed(cap)
            if "addsOnRepeat" in cap:
                adds[wire] = cap["addsOnRepeat"]
        # VIVO1 F8 (09-11): each withheld tool is shown as a stub, its title and that it is off, with no arguments, so a
        # request for it reaches its call and the App's refusal says it is off (NativeTurnLoop.Refused).
        # One the App names without a title has no stub (operation-labels «ficha»: false).
        stubs = {wires.name(name) for name, title in titled if name and title and name not in wire_to_op.values()}
        for name, title in titled:
            if name == RING_TOOL and title and name not in wire_to_op.values():
                # ALR5 (M2): a tool of its own, with the operation's risk in the catalog (ProductCatalog: low and
                # reversible, confirmed in no mode), so its call is weighed as the whole tool's stop and snooze are.
                wire, schema = wires.name(name), json.loads(json.dumps(RING_STUB_SCHEMA))
                if meaning := (self.arguments.get(name) or {}).get("id"):
                    schema["properties"]["id"]["description"] = wires.cite(meaning)
                tools.append({"type": "function", "function": {
                    "name": wire, "description": f"{title}. {RING_STUB}", "parameters": schema}})
                wire_to_op[wire], risk[wire], effects[wire], confirms[wire] = name, "low_reversible", [], []
            elif name and title and name in held_whole and name not in wire_to_op.values():
                # ESE6: a tool of its own too, with the arguments, the constants and the risk the whole one has: the
                # App holds exactly the call the model makes, and the person's yes runs it.
                wire, tool, constants = self._whole(held_whole[name], wires, {})
                tool["function"]["description"] = f"{title}. " + (
                    MEMORY_OFF_WAY_STUB if name == MEMORY_OFF_WAY and message.get("memoryOff") is False else HELD_STUB)
                tools.append(tool)
                wire_to_op[wire] = name
                risk[wire], effects[wire], confirms[wire] = self._weighed(held_whole[name])
                if "addsOnRepeat" in held_whole[name]:
                    adds[wire] = held_whole[name]["addsOnRepeat"]
                if constants:
                    constants_of[name] = constants
            elif name and title and name not in wire_to_op.values():
                stub = MEMORY_ON_STUB if name in MEMORY_ON_STUBBED and message.get("memoryOff") is False else OFF_STUB
                tools.append({"type": "function", "function": {
                    "name": wires.name(name), "description": f"{title}. {stub}",
                    "parameters": {"type": "object", "properties": {}}}})
        self.tools, self.wire_to_op, self.risk, self.effects, self.confirms = tools, wire_to_op, risk, effects, confirms
        self.adds = adds
        self.wires, self._stubs = wires, stubs
        self.withheld = {wires.name(op): op for op in withheld if op not in wire_to_op.values()}
        if absent := [wire_to_op[wire] for wire, modes in confirms.items() if modes is None]:
            self._log("configure.confirms_absent", time.perf_counter(), None, operations=absent)
        # ING5: the App names the groups in Spanish; with the harness in English each is said by its English name.
        areas = list(dict.fromkeys(harness_language.t(str(cap["group"])) for cap in capabilities if cap.get("group")))
        # The person's texts in their fixed places (behavior.py): with the factory's this is the text written before.
        # MEM4: the switch the App read, for the check's rule «memory_off_empty» (only an «off» said: none said, unknown).
        self._switch_off = message.get("memoryOff") is True
        self._card_now = card_profile_now(message.get("cardProfile"))
        # MEM8: on, as the App read it, beside a memory call held whole (REM7: the field comes only then).
        self._switch_on = message.get("memoryOff") is False
        self.system = (behavior.head(chosen) + RULES + (CAN_DO_AREAS.format(areas="; ".join(areas)) if areas else "")
                       + (VERSION_WHERE.format(call=wires.name("assistant.status"), newer=VERSION_NEWER.format(
                          call=wires.name("baxy.update")) if "baxy.update" in wire_to_op.values() else "")
                          if "assistant.status" in wire_to_op.values() else "")
                       + card_profile_fact(message.get("cardProfile"))
                       + model_in_use_fact()
                       + (MEMORY_HELD_FACT.format(call=wires.name(MEMORY_TOOL), state=MEMORY_HELD_PROFILE
                                                  if message.get("memoryOff") is False else MEMORY_HELD_OFF)
                          + "".join(sentence.format(call=wires.name(tool), save=wires.name(MEMORY_TOOL))
                                    for tool, sentence in MEMORY_HELD_ALSO
                                    if tool in held_whole and wires.name(tool) in stubs)
                          if MEMORY_TOOL in held_whole and wires.name(MEMORY_TOOL) in stubs
                          else MEMORY_OFF_FACT.format(call=wires.name("baxy.settings.set") + ' {"setting": "tool_profile", '
                                                      '"value": "diario"}')
                          if MEMORY_TOOL in self.withheld.values() and "baxy.settings.set" in wire_to_op.values() else "")
                       + behavior.tail(chosen))
        if own := behavior.custom(chosen):
            self._log("configure.behavior", time.perf_counter(), None, own=own)
        self.constants = constants_of
        if aids:
            # A session's aid in the tools themselves, once: its own trace row, as the aids of a turn.
            self._log("configure.aid", time.perf_counter(), None, aids=aids)
        return len(capabilities)

    def warm(self, on_progress: Callable[[int, int], None] | None = None,
             on_working: Callable[[], None] | None = None) -> None:
        """Process the tools and the system prompt once, so every turn starts from a cached prefix. Al máximo V1
        (2026-10-22): that state is kept on disk (LlmServer.save_prefix) with the prefix's tokens, and a start whose
        tools, system prompt, model and server are the same restores it instead (18.3 s → under 1 s). A prefix read
        again is waited for while the server advances through it (LlmServer.read_prefix), each advance told to
        ``on_progress`` (the sidecar tells the App, which waits as long as it comes). ARR6: a window of that read with no
        progress in which the server still worked is told to ``on_working`` (the App's window starts again)."""
        started = time.perf_counter()
        self._read_call_format()
        warm = {"messages": [{"role": "system", "content": self._system()}, {"role": "user", "content": "hola"}],
                "tools": self.tools, "max_tokens": 1, "chat_template_kwargs": {"enable_thinking": False}}
        key = self.server.prefix_key([warm])
        held = self.server.restore_prefix(key)
        if held is not None and isinstance(held.get("prefix_tokens"), int):
            self.prefix_tokens = self.server.kept = held["prefix_tokens"]
            self._log("warm.prefix", started, None, restored=True)
            return
        try:
            reply = self.server.read_prefix(warm, on_progress, on_working=on_working)
        except Exception as error:
            # ARR6 (RVARR6 2): a read that ended says what its windows with no progress saw, as one that finished does.
            self._log("warm.prefix", started, None, restored=False, failed=type(error).__name__, **self._windows_seen())
            raise
        self.prefix_tokens = self.server.kept = int((reply.get("usage") or {}).get("prompt_tokens") or 0)
        # The file holds the slot: only the prefix (the tools and the system prompt) may be in it, never a person's
        # conversation, so it is saved only before any turn of this process reached the model.
        saved = not self._turned and self.server.save_prefix(key, {"prefix_tokens": self.prefix_tokens})
        self._log("warm.prefix", started, None, restored=False, saved=saved, **self._windows_seen())

    _load_traced = False

    def loaded(self, failed: str | None) -> None:
        """ARR7: the model's load in the trace, once a process (``warm.load``): the seconds from the server's launch to
        its /health 200 or to the load's end (LlmServer.load_s, also the row's ms), each window of the load (its end in
        seconds, pages touched, bytes read, whether the server worked in it) and, when it ended, what was raised
        (``failed``)."""
        if self._load_traced:
            return
        self._load_traced = True
        load_s = getattr(self.server, "load_s", None)
        self._log("warm.load", time.perf_counter() - (load_s or 0.0), None, load_s=load_s,
                  windows=list(getattr(self.server, "load_windows", None) or []), **({"failed": failed} if failed else {}))

    def _windows_seen(self) -> dict[str, Any]:
        """ARR6: the prefix read's windows with no progress (LlmServer.prefix_windows) and how many were taken as the
        server working, for the trace; nothing when there were none."""
        windows = list(getattr(self.server, "prefix_windows", None) or [])
        return {"worked": getattr(self.server, "prefix_worked", 0), "windows": windows} if windows else {}

    def _read_call_format(self) -> None:
        """MOD3 (MOD2, mind.py:3236: «<tool_call>» had to be one token, and only Qwen's vocabularies have it, so no other
        model started): how this model writes a call, from its own template (call_format.derive), and the token that
        opens one: the opening's first piece when it is one token of its vocabulary (Qwen3.5's «<tool_call>»), which is
        never sampled where no call may be written (logit_bias). With no such token nothing is forbidden there, and a
        call written as text is read by its form (_next). A server that renders no template (the translator to Ollama or
        an API) keeps the format it had, and its calls go back as the model wrote them (CLI3); a server that refused a
        probe (an HTTP status) keeps it too, with the aid as it was (RVT4, C1): both are said in the trace
        («warm.format_unread»). A format other than the one the mind was measured with, or none, is said in the trace
        («warm.format») with what it leaves off; the start goes on."""
        started = time.perf_counter()
        render = getattr(self.server, "render", None)
        # MODX2 (MOD2: Ministral-3-8B, 500 «conversation roles must alternate» on every turn): a template that wants the
        # two sides to alternate is read first, so the probes below and every request after are joined as it wants.
        if render is not None and hasattr(self.server, "alternate"):
            self.server.alternate = alternation.required(render)
        if hasattr(self.server, "thinking_close"):
            try:
                self.server.thought_end = self.server.thinking_close()
            except Exception:  # noqa: BLE001 - no mark read: replies come as the 1.5.5 had them, nothing taken off
                self.server.thought_end = None
        self.card = model_card.card_for(getattr(self.server, "declared", None) or {})
        if self.card.decide or self.card.thinking_budget or self.card.doubt is not None:
            self._log("warm.card", started, None, card=self.card.name, decide=self.card.decide,
                      thinking_budget=self.card.thinking_budget, doubt=self.card.doubt)
        self._no_template = False
        try:
            fmt = formats.derive(render) if render is not None else formats.CALIBRATED
        except formats.Unrendered as unread:
            fmt = formats.CALIBRATED
            self._no_template = isinstance(unread, formats.NoTemplate)
            self._log("warm.format_unread", started, None, status=unread.status,
                      calls_as_written=not self._no_template)
        if self._no_template:  # API1: the translator's model reads the types as JSON Schema (_nulls_back)
            self.tools = [{**tool, "function": {**tool["function"], "parameters": _nulls_back(
                tool["function"]["parameters"], self._catalog_schemas.get(tool["function"]["name"]))}}
                if "parameters" in tool["function"] else tool for tool in self.tools]
        self.call_format = fmt
        if hasattr(self.server, "call_format"):
            self.server.call_format = fmt
        mark = fmt.first_mark if fmt is not None else ""
        tokens = self.server.tokenize(mark) if mark else []
        self.call_tokens = tokens if len(tokens) == 1 else []
        if hasattr(self.server, "text_calls_by_form"):
            self.server.text_calls_by_form = self.text_calls_by_form()
        if fmt != formats.CALIBRATED:
            off = [part for part, on in (
                ("call_bias", bool(self.call_tokens)), ("doubt", bool(self.call_tokens)),
                ("stub_stop", fmt is not None and fmt.again is not None),
                ("prefill", fmt is not None and bool(fmt.user_open and fmt.turn_end)),
                ("fill", fmt is not None), ("calibrated_sampling", False)) if not on]
            self._log("warm.format", started, None, opening=None if fmt is None else fmt.opening,
                      bools_as_text=None if fmt is None else fmt.bools_as_text,
                      nulls_as_text=None if fmt is None else fmt.nulls_as_text, off=off,
                      alternate=bool(getattr(self.server, "alternate", False)))

    def notice_of(self) -> str:
        """The notice of the person's turn while the App runs its call (NOTICE_ASK): the model's words for that call,
        written from the turn's conversation with the call still running, words only and greedy, on the GPU the call
        leaves idle. Empty, and nothing asked of the model, when no call of a person's turn is running or in a turn kept
        out of the trace (its words would be said aloud); empty too when it wrote nothing usable or one of the turn's
        earlier notices (a form compare), or the call failed."""
        turn = self._turn
        if not turn or not turn.get("awaiting") or turn.get("private"):
            return ""
        said = turn.setdefault("notices", [])
        ask = NOTICE_ASK.format(said=NOTICE_SAID.format(said=", ".join(f"«{s}»" for s in said)) if said else "")
        notice = {"messages": [{"role": "system", "content": self._system()}, *self._history(self._seen(turn)),
                               {"role": "tool", "tool_call_id": turn["awaiting"], "content": f"{NOTICE_RUNNING}\n{ask}"}],
                  "tools": self.tools, "max_tokens": NOTICE_WRITTEN, "temperature": 0.0, "seed": self.seed,
                  "tool_choice": "none",
                  "logit_bias": [[token, False] for token in self.call_tokens],
                  "chat_template_kwargs": {"enable_thinking": False}}
        started = time.perf_counter()
        try:
            reply = self.server.chat(notice, timeout=self._notice_budget)
            written = str(reply["choices"][0]["message"].get("content") or "")
        except Exception:  # noqa: BLE001 - a notice that could not be written is not said; the turn goes on as it was
            self._log("turn.notice", started, None, operation=turn.get("calling"), content=None, written="")
            return ""
        phrase = " ".join(written.strip().strip("«»\"'“”").split())
        usable = (bool(phrase) and reply["choices"][0].get("finish_reason") != "length"
                  and "\n" not in written.strip() and "<" not in phrase
                  and not formats.written_call(written, self.call_format, self._wires(),
                                               self.text_calls_by_form())  # MOD3: nor a call written as JSON
                  and len(phrase) <= NOTICE_MAX_CHARS and len(phrase.split()) <= NOTICE_MAX_WORDS
                  and _words(phrase) not in {_words(s) for s in said})
        if usable:
            said.append(phrase)
        self._log("turn.notice", started, reply, operation=turn.get("calling"), content=phrase if usable else None,
                  written=written)
        return phrase if usable else ""

    def title_of(self, conversation: list[Any], open_now: bool = False) -> str:
        """The model's name for a conversation that closed (TITLE_ASK), from the conversation as export_session gave it:
        the session's own messages rendered as the slot holds them, the ask after them, greedy and typed (TITLE_SCHEMA).
        Empty, and the model not asked, when the person never asked anything in it; empty too when what it wrote is not
        the schema, was cut, or goes past TITLE_ACCEPTED_WORDS. The name is never written to the trace: it is made of the
        conversation's words, and a private turn keeps them out of it. ``open_now`` (VISTA1): the conversation is still
        open, so the ask leaves it empty when the person has not said yet what it is about."""
        return self.title_asked(conversation, open_now)[0]

    def title_asked(self, conversation: list[Any], open_now: bool = False) -> tuple[str, bool]:
        """title_of, and whether the model answered the ask (VISTA3, RVL29 A2): the schema came back with hay_tema (or, for
        a closed conversation, with its title). A conversation too early to be named (TITLE_OPEN_FROM_TURN), an ask that
        gave way to a request, that failed or that never reached a model is not an answer: the App does not count it."""
        conv = self._without_memory_calls([m for m in conversation if isinstance(m, dict)
                                           and m.get("role") in {"user", "assistant", "tool"}])
        spoken = [str(m.get("content") or "") for m in conv if m.get("role") == "user"
                  and not str(m.get("content") or "").startswith("[")]
        said = " ".join(spoken)
        if not said.strip():
            return "", False
        if open_now and sum(1 for words in spoken if words.strip()) < TITLE_OPEN_FROM_TURN:
            # VISTA3 (RVL29 A1): after the first turn the 4B can take for the subject what only BAXY said («No, déjalo.» →
            # «Confirmación pendiente»); from the second the person has spoken twice. By form: nothing is asked before.
            return "", False
        english = language_id.said_in(said, "es") == "en"
        ask = (TITLE_ASK_OPEN_EN if english else TITLE_ASK_OPEN) if open_now else (TITLE_ASK_EN if english else TITLE_ASK)
        body = {"messages": [{"role": "system", "content": self._system()}, *self._history(conv),
                             {"role": "user", "content": ask}],
                "tools": self.tools, "tool_choice": "none", "max_tokens": TITLE_WRITTEN, "temperature": 0.0,
                "seed": self.seed, "chat_template_kwargs": {"enable_thinking": False},
                "response_format": {"type": "json_schema", "json_schema": {
                    "name": "titulo", "schema": TITLE_SCHEMA_OPEN if open_now else TITLE_SCHEMA}}}
        started = time.perf_counter()
        try:
            # Nobody waits for a name: it ends as soon as a request does (LlmServer._aside; revisión total, M5).
            reply = self.server.chat(body, timeout=TITLE_SECONDS, gives_way=True)
            choice = reply["choices"][0]
            named = json.loads(str(choice["message"].get("content") or ""))
        except Exception as error:  # noqa: BLE001 - no name: the App keeps the conversation's first sentence and its date
            self._log("session.title", started, None, named=False, gave_way=isinstance(error, Yielded))
            return "", False
        answered = isinstance(named, dict) and (named.get("hay_tema") in (True, False) if open_now else "titulo" in named)
        if open_now and not (isinstance(named, dict) and named.get("hay_tema") is True):
            # no subject yet (or not the schema): no name, and the App asks again after the next turn
            self._log("session.title", started, reply, named=False, words=0, cut=choice.get("finish_reason") == "length",
                      subject=False)
            return "", answered
        title = named.get("titulo") if isinstance(named, dict) else None
        title = " ".join(str(title).strip().strip("«»\"'“”").split()) if isinstance(title, str) else ""
        usable = (bool(title) and choice.get("finish_reason") != "length" and "\n" not in str(named.get("titulo"))
                  and len(title) <= TITLE_MAX_CHARS and len(title.split()) <= TITLE_ACCEPTED_WORDS)
        # how long it was, never what it said: a name past the limit is told from one that was not the schema
        self._log("session.title", started, reply, named=usable, words=len(title.split()),
                  cut=choice.get("finish_reason") == "length")
        return (title if usable else ""), answered

    def _without_memory_calls(self, conv: list[dict[str, Any]]) -> list[dict[str, Any]]:
        """VISTA3 (RVL29 N1): the conversation a name is made from, without the memory.* calls and what they returned: the
        trace keeps those turns private (the operation's name, as everywhere here), and a name written after what memory
        gave could quote it, to be kept with the conversation and shown in the history after every turn. An assistant
        message left with no call and no words goes too."""
        private = {c["id"] for m in conv for c in m.get("tool_calls") or []
                   if self.wire_to_op.get(c["function"]["name"], "").startswith("memory.")}
        if not private:
            return conv
        kept: list[dict[str, Any]] = []
        for message in conv:
            if message.get("role") == "tool" and message.get("tool_call_id") in private:
                continue
            calls = message.get("tool_calls")
            if calls and any(c["id"] in private for c in calls):
                rest = [c for c in calls if c["id"] not in private]
                message = {key: value for key, value in message.items() if key != "tool_calls"} | (
                    {"tool_calls": rest} if rest else {})
                if not rest and not str(message.get("content") or "").strip():
                    continue
            kept.append(message)
        return kept

    @property
    def notices_are_slow(self) -> bool:
        """Whether a notice takes longer here than NOTICE_SECONDS: the model then reads for long after a call that ended
        while it was written (the App still says it, turn.notice.result ``slow``)."""
        return self._notice_budget > NOTICE_SECONDS

    def _system(self, beat: bool = False) -> str:
        # Constant, so the prefix (tools, system, earlier messages) never changes between turns and is never re-read.
        return BEAT_SYSTEM if beat else self.system

    @staticmethod
    def _seen(turn: dict[str, Any]) -> list[dict[str, Any]]:
        """The conversation the model reads in this turn: the whole of it, but in the turn of a routine's phrase (RUT10)
        only that turn, from its clock on, as a conversation of its own."""
        conv, alone = turn["conv"], turn.get("alone")
        at = next((i for i, m in enumerate(conv) if m is alone), None) if alone is not None else None
        return conv if at is None else conv[at:]

    def _history(self, conv: list[dict[str, Any]]) -> list[dict[str, Any]]:
        """The conversation as a request sends it: every request and the prefill render it alike (aid
        «calls_as_written»), or the prefill's text would not be the next prompt's start. MOD3: only for a template that
        writes a call's boolean as Python's «True» (call_format.CallFormat.bools_as_text, Qwen3.5's «| string»), or its
        null as «None» (DIAX2, nulls_as_text); any other writes it as it came. CLI3: a server that renders no template
        (the translator to an API or to Ollama, call_format.NoTemplate) keeps the 4B's format but gets the calls as the
        model wrote them: there a null given as the text «null» is the text "null" of a tool_use, and the model by API
        wrote it so in the clicks after it (16 of 16 refused on the new machine of 18-11, after the switch from the 4B).
        The factory's llama-server keeps the aid even when it refused a probe of the format (RVT4, C1)."""
        fmt = self.call_format
        on = (_aid_on("calls_as_written") and fmt is not None and not self._no_template
              and (fmt.bools_as_text or fmt.nulls_as_text))
        return _as_written(conv, nulls=fmt.nulls_as_text) if on and fmt is not None else conv

    def _sampling(self) -> dict[str, float]:
        """MOD3: the decision's sampling past its temperature: Qwen3's recommended (DECIDE_SAMPLING), measured with the
        4B, for a model whose template writes calls as the one it was measured on (call_format.CALIBRATED); for any
        other, nothing, so the server's own hold: those the model file declares (general.sampling.*) when it does."""
        return dict(DECIDE_SAMPLING) if self.call_format == formats.CALIBRATED else {}

    def _decide_sampling(self) -> dict[str, Any]:
        """MODX2: the decision's sampling: the model's card's (model_card.Card.decide, its temperature the one
        BAXY_RENEW_DECIDE_TEMPERATURE sets when a bench's arm sets it), or, with none, what the mind always sent: its
        temperature and _sampling."""
        if not self.card.decide:
            return {"temperature": self.decide_temperature, **self._sampling()}
        sampling = {"temperature": self.decide_temperature, **self.card.decide}
        if os.environ.get("BAXY_RENEW_DECIDE_TEMPERATURE", "").strip():
            sampling["temperature"] = self.decide_temperature
        return sampling

    def _thinking(self, body: dict[str, Any]) -> None:
        """MODX2: a card that lets the model reason before it decides (model_card.Card.thinking_budget): its template's
        thinking on and llama-server's budget of thinking tokens for this request (thinking_budget_tokens, which a
        request sets over the server's --reasoning-budget 0: measured on b11609), on top of the decision's own."""
        if self.card.thinking_budget:
            body["chat_template_kwargs"] = {"enable_thinking": True}
            body["thinking_budget_tokens"] = self.card.thinking_budget
            body["max_tokens"] = int(body.get("max_tokens") or DECISION_TOKENS) + self.card.thinking_budget

    def _doubt_threshold(self) -> float:
        """MODX2: layer 0's threshold: BAXY_S1_DOUBT when set (a bench's arm), else the model's card's (None: the
        mind's own, _threshold); none with the owner's switch off."""
        if self.card.doubt is not None and os.environ.get("BAXY_S1_DOUBT") is None and not system_one_off():
            return max(0.0, min(1.0, self.card.doubt))
        return _threshold("BAXY_S1_DOUBT")

    def text_calls_by_form(self) -> bool:
        """MOD3 (review REVX1, F1): whether a call written as text is read by its form (JSON, control tokens, a tool's
        name as called: call_format.written_call), which only a model whose call opens with no token of its own needs:
        nothing keeps its words from being a call. With one (Qwen3.5's «<tool_call>», never sampled where no call may be
        written), only the marks of its opening, as the 1.5.4 read them, so a reply that explains a JSON or names
        «<|im_end|>» is said as it was."""
        return not getattr(self, "call_tokens", [0])

    def _wires(self) -> list[str]:
        """The names the model calls its tools by (a call written as text is told by them: call_format.written_call)."""
        return [str((tool.get("function") or {}).get("name") or "") for tool in self.tools if isinstance(tool, dict)]

    def _doubt_of(self, reply: dict[str, Any] | None, nth: int = 0) -> dict[str, Any] | None:
        """doubt.read in this model's call format (MOD3); None with no format read. A format whose opening's first
        piece is not one token (Llama 3.2's «{"name":», Gemma 4's «<|tool_call>call:») never matches a sampled token:
        its calls read None and its words full confidence, so the doubt holds nothing for that model."""
        fmt = self.call_format
        return None if fmt is None else read_doubt(reply, nth, fmt.first_mark, fmt.name_open, fmt.name_stop)

    @staticmethod
    def _waits(pending: dict[str, Any] | None) -> bool:
        """Whether the App says a call waits for the person's «sí» with these words."""
        return bool(isinstance(pending, dict) and pending.get("operation") and not pending.get("ended"))

    def _confirming(self, pending: dict[str, Any] | None) -> str | None:
        """The tool of the call that waits for the person's «sí» with these words, as the App says it, or None."""
        return self.wires.name(str(pending["operation"])) if self._waits(pending) else None  # type: ignore[index]

    @classmethod
    def _pending_op(cls, pending: dict[str, Any] | None) -> str | None:
        """The operation a «sí» with these words would confirm, as the App says it (aid «answer_check»: what a
        confirm_pending call did)."""
        return str(pending["operation"]) if cls._waits(pending) else None  # type: ignore[index]

    @staticmethod
    def _ended(pending: dict[str, Any] | None) -> dict[str, Any] | None:
        """The call whose question ended unanswered just before these words, as the App says it, or None."""
        return pending if isinstance(pending, dict) and pending.get("operation") and pending.get("ended") else None

    def _pending_note(self, pending: dict[str, Any] | None) -> str:
        """The call the kernel holds for the person's yes, when one is: after «sí» the model called that tool again
        instead of answering it (e2e practice E021, 3 of 3), and the kernel only asked again."""
        if not isinstance(pending, dict) or not pending.get("operation") or pending.get("ended"):
            return ""
        wire = self.wires.name(str(pending["operation"]))
        arguments = pending.get("arguments")
        shown = f" {json.dumps(arguments, ensure_ascii=False)}" if isinstance(arguments, dict) else ""
        return (_t("\n[Espera el sí de la persona: {0}{1}. Si sus palabras contestan a tu pregunta, llama a "
                   "confirm_pending con answer yes, no o unclear.]").format(wire, shown))

    @staticmethod
    def _unsure_note(unsure: list[tuple[str, float]]) -> str:
        """The words of a spoken request the ear was not sure of (voice.Heard), told as a fact the model weighs."""
        if not unsure:
            return ""
        words = ", ".join(f"«{word}» ({round(p * 100)} %)" for word, p in unsure)
        return "\n" + UNSURE_NOTE.format(words=words)

    def _clock(self) -> str:
        # The time is a message of its own just before the person's words (the end of the prompt, the only part that is
        # new anyway). Appended to their words it was copied into arguments: a clipboard text and a web query carried
        # «[Thursday 15/10/2026 04:21 hora local…]» (2026-10-15). It also says no tool has run yet in this turn: the
        # last «[En este turno: …]» the model saw was the previous turn's, and lines of turns without calls were false
        # 24 % of the time against 6 % (falsedades p5-p8); decision2 on the notebook gained by that mechanism (P041
        # stopped inventing, P049 stopped looking up the clock): 227/230 vs 226. Al máximo 8.1: and the session's calls.
        # Plan c3 (estado explícito): and that what the results above show is of when they were read (STALE_TURNS).
        ran = str(self._ran_count or _t("ninguna"))
        if self._ran:
            last = "" if len(self._ran) == self._ran_count else _t(", las {0} últimas").format(len(self._ran))
            ran += f"{last} ({' / '.join(self._ran_told(self._captures_kept))})"
        # PERF1: and, while a start stands in for the person's tool profile, which runs (card_profile_now). PERF3 (RVS15
        # A-e): while no clock still in the conversation says it (+82 tokens each turn that stayed in the history); nothing
        # above is written again, and once the trim takes it the next clock says it.
        card = self._card_now if self._card_now and not any(
            message["role"] == "user" and str(message.get("content") or "").startswith(CLOCK_MARK)
            and str(message.get("content") or "").endswith(self._card_now + "]") for message in self.conversation) else ""
        return (_t("{0} {1}; los campos que terminan en Utc van en UTC; turno nuevo: aún no se ejecutó ninguna "
                   "herramienta en este turno{2}; llamadas a herramientas en esta sesión: {3}{4}]").format(
            CLOCK_MARK, self._clock_time(), STALE_TURNS if self._ran_count else '', ran, card))

    @staticmethod
    def _clock_time() -> str:
        """The clock's time, to the minute: the only part of a turn's prompt the time changes (early.py compares it).
        VER1 (PR-03): the time first, then the date year first, as ISO 8601 writes it (the form every date argument and
        result already has). The 4B carries a number of the date into the one beside it: as «Monday 09/11/2026 22:10» it
        read the 11th for the day (of 54 alarms asked for another day, «mañana», «en tres días», «el viernes», 30 were
        set for the day asked) and as «Monday 2026-11-09 22:10» it read 11 for the hour («son las 23:10», 7 of 30
        answers to the time; none with the time first). So the time stands first, apart from the date."""
        return Mind._clock_text(_dt.datetime.now().astimezone())

    @staticmethod
    def _clock_text(now: _dt.datetime) -> str:
        """The clock line's reading of a moment (banco.fix_clock tells a fixed one in this same form).
        HOR4: the part of the day told beside the 24-hour time, as the RAE's DPD reads the hours («las diez de la
        noche», «hora»). The model turned 22:17 into «11:17 PM» and 00:10 into «11:10 de la mañana» itself (HOR2: 23 of
        144 answers to the time on 1.5.1); with the part told, 9 of 144 (HOR3). A 12-hour reading told too took them to
        0, but then the line read as the whole answer and the model counted other days' dates itself instead of calling
        system.time («deadline de 10 días» → «hace 10 días»; HOR3: dates 66 → 56-61 of 130, and «faltan 114 días» for
        97 with a hint). With the part alone the dates held (72 of 130)."""
        offset = now.strftime("%z")
        return _t("{0} hora local ({1}), UTC{2}:{3}, {4}").format(
            now.strftime('%H:%M'), Mind._day_part(now.hour), offset[:3], offset[3:5], now.strftime('%A %Y-%m-%d'))

    @staticmethod
    def _day_part(hour: int) -> str:
        """The part of the day an hour of the 24-hour clock falls in, in the language in use (HOR4's, by the DPD's
        reading of the hours). English tells the evening apart («7 in the evening»), where Spanish says «las siete de
        la tarde»: its two last hours before the night have their own text in the English data."""
        if 18 <= hour < 20 and harness_language.current() == harness_language.ENGLISH:
            return _t("de la tarde, pasadas las seis")
        return (_t("de la noche") if hour == 0 or hour >= 20 else _t("de la madrugada") if hour < 6 else
                _t("de la mañana") if hour < 12 else _t("del mediodía") if hour == 12 else _t("de la tarde"))

    @staticmethod
    def _now() -> _dt.datetime:
        """The turn's moment, with its offset: what a capture's age is told from (CAPTURE_AGE_NOTE)."""
        return _dt.datetime.now().astimezone()

    @staticmethod
    def _today() -> _dt.date:
        """The clock's date, the one the clock line tells the model (the rule «future_past» of the answer check)."""
        return _dt.datetime.now().astimezone().date()

    # ---- turn ----------------------------------------------------------------------------------------------
    # One conversation for the whole session (native loop): every tool call the model made, every verified result that
    # came back as a tool message and every answer stay in it, turn after turn. The model reads what was really run in
    # earlier turns, not a retelling of it: a history of bare «Listo, abrí Steam» replies without the calls behind them
    # taught it to answer «Listo» without calling (2026-10-15 01:52, diagnosed on the notebook against the journal).
    # Parallel calls run in order, one per round trip.
    def new_session(self, history: list[dict[str, Any]] | None = None) -> None:
        """Start a fresh conversation, optionally from earlier plain exchanges (a bench case's context)."""
        self._turn = self._beat = None
        self._opened_places = ""
        self.trimmed_turns = 0
        self._refs, self._ref_of, self._ids, self._ref_count = {}, {}, 0, 0
        self._ran, self._ran_ids, self._ran_count = [], [], 0
        self._calls = []
        self._last_completed = None
        self._states = []
        self._memory_was_off = False
        # SEG9: the window and the Cancel (dialog.cancel) of the dialog the last close's result told (DIALOG_NOTE), or None.
        # SEG12 (RVS6 A-3): with that dialog's buttons; None once it was pressed or the App says no dialog waits.
        self._close_cancel: tuple[str, str, tuple[str, ...]] | None = None
        self._guide = None
        self._guide_mark, self._guide_unsaved = None, None
        self._heard_last = ""
        self._recalled, self._recalled_names = set(), set()
        self._recalled_waits = None
        self.conversation = [{"role": m["role"], "content": m["content"]} for m in history or []
                             if m.get("role") in {"user", "assistant"} and str(m.get("content") or "").strip()]

    def export_session(self) -> list[dict[str, Any]]:
        """The session's conversation as it stands (calls and results included), for the App to keep with the session it
        shows (design v4, Sessions); it is asked for between turns. Its last element is the session's own state (review
        2026-10-22: the short references and the ids, or after a relaunch ref:r1 stood for another address; al máximo
        8.1: the session's calls); the App keeps the array as it is."""
        state = {"role": SESSION_STATE, "refs": self._refs, "ids": self._ids, "ran": self._ran,
                 "ran_ids": self._ran_ids, "ran_count": self._ran_count, "states": self._states}
        if self._calls is not None:
            state["calls"] = [list(call) for call in self._calls]
        if harness_language.current() != harness_language.SPANISH:
            state["lang"] = harness_language.current()  # ING5: a session kept before the setting is a Spanish one
        if self._recalled:
            # PRIV3 (RVS39 A3): the names memory gave, folded, with the session the App keeps on this PC beside the memory
            # results its conversation shows, and gone with it: taken up, a body left out or a turn cut before it was
            # kept is still memory's. Never in the conversation the model reads, the trace or the session's title.
            # PRIV4 (RVS41 A4): only the names the guard compares (_recalled_sent), never every word memory gave.
            state["recalled"] = {"names": sorted(self._recalled_names)}
        return json.loads(json.dumps([*self.conversation, state], ensure_ascii=False))

    def load_session(self, conversation: list[Any]) -> None:
        """Go back to a kept session: its conversation exactly as exported, so the model reads what really ran."""
        self.new_session()
        state = next((m for m in conversation if isinstance(m, dict) and m.get("role") == SESSION_STATE), {})
        if (state.get("lang") or harness_language.SPANISH) != harness_language.current():
            # ING5: kept with the harness in the other language: its clock lines, receipts and answers are in it, and
            # read now they would be the last thing the model read. The App still shows it; the model starts anew.
            self._log("session.other_language", time.perf_counter(), None, lang=state.get("lang") or "es")
            return
        if isinstance(state.get("refs"), dict):
            self._refs = {str(ref): str(value) for ref, value in state["refs"].items()}
            self._ref_of = {value: ref for ref, value in self._refs.items()}
            self._ref_count = max((int(ref[len(REF_PREFIX):]) for ref in self._refs
                                   if ref.startswith(REF_PREFIX) and ref[len(REF_PREFIX):].isdecimal()), default=0)
        self._ids = state["ids"] if isinstance(state.get("ids"), int) and state["ids"] > 0 else 0
        self.conversation, unanswered = self._answered([self._current_names(m) for m in conversation if isinstance(m, dict)
                                                        and m.get("role") in {"user", "assistant", "tool"}])
        if isinstance(state.get("ran_count"), int) and isinstance(state.get("ran"), list):
            self._ran = [self._current_ran(str(entry)) for entry in state["ran"]][-SESSION_CALLS:]
            self._ran_count = state["ran_count"]
            ids = state.get("ran_ids")
            self._ran_ids = ([i if isinstance(i, str) else None for i in ids][-SESSION_CALLS:]
                             if isinstance(ids, list) and len(ids) == len(state["ran"]) else [None] * len(self._ran))
            for wire in unanswered:
                self._ran_add(wire, NO_RESULT_RAN)
        else:
            # Kept before 8.1: how many calls its conversation shows (their results are in it), never «none».
            self._ran_count = sum(1 for m in self.conversation for c in m.get("tool_calls") or []
                                  if c.get("function", {}).get("name") != ASK_USER["function"]["name"])
        states = state.get("states")
        self._states = ([s for s in states if isinstance(s, dict) and isinstance(s.get("op"), str)][-SESSION_CALLS:]
                        if isinstance(states, list) else [])
        calls = state.get("calls")
        # Kept before «answer_check» (or written otherwise): what ran in it is not known whole, and nothing is checked
        # against the session's calls.
        self._calls = (list(dict.fromkeys((str(c[0]), c[1], c[2]) for c in calls)) if isinstance(calls, list) and all(
            isinstance(c, list) and len(c) == 3 and isinstance(c[1], bool) and isinstance(c[2], bool) for c in calls)
            else None if any(m.get("tool_calls") for m in self.conversation) else [])
        recalled = state.get("recalled")
        if isinstance(recalled, dict):
            self._recalled_names = {str(name) for name in recalled.get("names") or []}
            self._recalled = set(self._recalled_names)
        self._keep_recalled(self.conversation, taken_up=not isinstance(recalled, dict))
        self._trim()

    def _current_names(self, message: dict[str, Any]) -> dict[str, Any]:
        """A kept message whose calls name their tools as this catalog shows them: a session kept with an older catalog
        says the plain name of a tool renamed since (wire.Wires), which is no tool the model is offered now."""
        calls = message.get("tool_calls")
        if not isinstance(calls, list) or not any(self._renamed(c) for c in calls):
            return message
        return {**message, "tool_calls": [
            {**c, "function": {**c["function"], "name": self.wires.name(self.wires.known(c["function"]["name"]))}}
            if self._renamed(c) else c for c in calls]}

    def _renamed(self, call: Any) -> bool:
        name = call.get("function", {}).get("name") if isinstance(call, dict) and isinstance(
            call.get("function"), dict) else None
        op = self.wires.known(name) if isinstance(name, str) else None
        return op is not None and self.wires.name(op) != name

    def _current_ran(self, entry: str) -> str:
        """A kept line of the session's calls («wire → how it ended») with its tool as this catalog shows it."""
        wire, arrow, rest = entry.partition(" → ")
        op = self.wires.known(wire) if arrow else None
        return f"{self.wires.name(op)}{arrow}{rest}" if op is not None else entry

    @staticmethod
    def _answered(conversation: list[dict[str, Any]]) -> tuple[list[dict[str, Any]], list[str]]:
        """A kept conversation where every call has its result, and the calls that may have run without one (their wire
        names). Auditoría de la mente (w8, 2026-10-23): the App keeps a session between turns, and a turn may be left
        open there (BAXY's question waiting for its answer, a call whose result never came); the open turn is not kept
        with it, so loaded back its calls had no result and the model read them as still open. Each gets what
        _close_open_calls writes: the first call of its message without one ASKED (a question) or NO_RESULT, the ones
        after it NOT_RUN, right after the results its message has."""
        answered = {m.get("tool_call_id") for m in conversation if m.get("role") == "tool"}
        closed: list[dict[str, Any]] = []
        missing: list[dict[str, Any]] = []
        unanswered: list[str] = []
        for message in [*conversation, None]:
            if message is None or message.get("role") != "tool":
                closed += missing
                missing = []
            if message is None:
                break
            closed.append(message)
            lacking = [c for c in message.get("tool_calls") or [] if isinstance(c, dict) and c.get("id") not in answered]
            for index, call in enumerate(lacking):
                wire = str((call.get("function") or {}).get("name") or "?")
                content = NOT_RUN if index else ASKED if wire == ASK_USER["function"]["name"] else NO_RESULT
                if content == NO_RESULT:
                    unanswered.append(wire)
                missing.append({"role": "tool", "tool_call_id": call.get("id"), "content": content})
        return closed, unanswered

    @staticmethod
    def _front_window(front: dict[str, Any] | None) -> str:
        """The window in front of the person when they spoke, as the App read it (encargo 119), or nothing."""
        title = str((front or {}).get("title") or "").strip()
        if not title:
            return ""
        if len(title) > FRONT_TITLE_CHARS:
            title = title[:FRONT_TITLE_CHARS] + "…"
        process = str((front or {}).get("process") or "").strip()
        return f"«{title}»" + (f" ({process})" if process else "")

    def _ran_last(self) -> str:
        """H-020 (RAN_LAST): what ran last before BAXY's question, when that question closed the turn of a call that
        completed and whose result gave a state of its own: the call as the model wrote it and the result's «…Status»
        fields as it gave them. A result with no such field has nothing to tell here, and the note stays as it was."""
        result = self.conversation[-2] if len(self.conversation) >= 3 else {}
        if result.get("role") != "tool" or not self._last_completed or self._last_completed[0] != result.get("tool_call_id"):
            return ""
        call = next((c["function"]["name"] for m in reversed(self.conversation[:-2]) for c in m.get("tool_calls") or []
                     if c.get("id") == result.get("tool_call_id")), "")
        states = self._last_completed[1]
        return RAN_LAST.format(call=call, states=states) if call and states else ""

    @classmethod
    def _named_note(cls, named: list[dict[str, Any]] | None) -> str:
        windows = [cls._front_window(window) for window in named or []]
        windows = [window for window in windows if window]
        return "\n" + NAMED_NOTE.format(windows=", ".join(windows)) if windows else ""

    def _dialog_press(self, words: str) -> str:
        """How the dialog's buttons are pressed (``words`` with the click's call), only when the profile has the click."""
        if "input.visible.click" not in self.wire_to_op.values():
            return ""
        return words.format(click=self.wires.name("input.visible.click"))

    def _dialog_told(self, state: Any) -> str:
        """DIALOG_NOTE for a dialog a close's result says is waiting (close_dialog.Waiting), or nothing; with the call that
        presses its buttons only when the profile has it."""
        if state is None:
            return ""
        self._close_cancel = ((state.window, state.cancel, state.buttons) if state.cancel in state.buttons and state.cancel
                              else None)
        # GUA10 (RVT10 A3): its buttons may not have been read; the note says so, and tells no call to press them.
        buttons = ", ".join(f"«{b}»" for b in state.buttons) or DIALOG_BUTTONS_UNREAD
        press = self._dialog_press(DIALOG_PRESS) if state.buttons else ""
        undone = "".join(DIALOG_UNDONE.format(undone=b) for b in state.undone)
        cancel = DIALOG_CANCEL.format(cancel=state.cancel) if state.cancel in state.buttons else ""
        window = DIALOG_WINDOW_CLOSED.format(app=state.app) if state.app else DIALOG_WINDOW_WAITING
        return "\n" + DIALOG_NOTE.format(window=window, buttons=buttons, press=press, undone=undone, cancel=cancel)

    def _cancel_told(self, turn: dict[str, Any], label: str, what: str) -> str:
        """SEG9: NOT_NAMED_YES_CANCEL when the held button is the Cancel the last close's result named of the dialog the App
        says is waiting (turn «dialog»: SEG12, RVS6 A-3, that same window with that dialog's buttons); nothing otherwise."""
        told, dialog = self._close_cancel, turn.get("dialog")
        if what != "dialog" or told is None or dialog is None or told != (dialog.window, label, dialog.buttons):
            return ""
        return NOT_NAMED_YES_CANCEL.format(label=label)

    def _ringing_note(self, ringing: list[dict[str, Any]] | None, asked: bool = False) -> str:
        """What rings now in the App (ALR1), as the turn's note, or nothing. ``asked``: BAXY's last words were a question."""
        rings = self._rings_told(ringing)
        note = RINGING_ASKED_NOTE if asked else RINGING_NOTE
        return "\n" + note.format(rings=rings, call=self.wires.name("schedule.alarms")) if rings else ""

    @staticmethod
    def _rings_told(ringing: list[dict[str, Any]] | None) -> str:
        """Each alarm or reminder ringing now with its id, words and time, or nothing."""
        rings = []
        for ring in ringing or []:
            ring_id = str((ring or {}).get("id") or "").strip()
            if not ring_id:
                continue
            title = str(ring.get("title") or "").strip()[:FRONT_TITLE_CHARS]
            kind = _t("la alarma") if ring.get("kind") == "alarm" else _t("el recordatorio")
            clock = str(ring.get("clock") or "").strip()
            rings.append(f"{kind} id {ring_id}" + (f" «{title}»" if title else "") + (_t(" de las {0}").format(clock) if clock else ""))
        return "; ".join(rings)

    @staticmethod
    def _ring_ids(ringing: list[dict[str, Any]] | None) -> set[str]:
        """The ids of what rings now, as _rings_told tells them."""
        return {str((ring or {}).get("id") or "").strip() for ring in ringing or []} - {""}

    def decide(self, request_id: Any, text: str, pending: dict[str, Any] | None = None,
               unsure: list[tuple[str, float]] | None = None, front: dict[str, Any] | None = None,
               named: list[dict[str, Any]] | None = None,
               ringing: list[dict[str, Any]] | None = None, dialog: dict[str, Any] | None = None) -> dict[str, Any]:
        """``unsure``: the words of a spoken request the ear was not sure of (voice.Voice.unsure). ``front``: the window
        in front of the person when they spoke, as the App read it (title, process), or None. ``named``: the open windows
        their words name. ``ringing``: the alarms and reminders ringing now in the App (id, kind, title, clock).
        ``dialog``: GUA6, the dialog a close left waiting that the App checked is still there (window, appId, buttons),
        or None."""
        from .close_dialog import told_dialog
        if told_dialog(dialog) is None:
            # SEG12 (RVS6 A-3): no dialog waits now (answered by hand, or gone): a later one is not the close's.
            self._close_cancel = None
        # F50: whether the ear's note was told, in the trace; a row without it had no word under voice.UNSURE_P. Its words
        # are the person's: only how sure the ear was.
        self._ear_unsure = [round(p, 3) for _, p in unsure or []]
        # Kept even if the decision fails: the App says how a question ended only once.
        self._ran_unanswered(self._ended(pending))
        # Review 2026-10-22: a decision that fails (the model server down, an error) takes back what it added, so the
        # next turn never reads an old request without its answer as one still to do.
        turn = self._turn
        if turn and turn.get("asked"):
            # The person's next words answer the model's own ask_user: they are that call's result, in the same loop, so
            # the steps already run stay in the conversation and are never run again. A new request instead of an
            # answer reaches the model the same way, and the model reads it as what it is.
            # Renew al máximo (auditoría de confirmaciones, 2026-10-23): what waits for the person's «sí» is what the App
            # says with these words, not what waited when the turn began: a confirmation dropped or expired since then
            # was approved with the answer to the question (the old file, after «sí pero el otro» → «¿cuál?» → «el
            # informe»), and one asked since then got nothing_pending.
            # APPB18E (revisión de APPB18E, G-A): the turn as it was, so a failed answer takes back its marks too: with
            # act_asked left set, the next answer went past ACT_NOTE's chain and the act told with no call was spoken.
            before = {key: list(value) if isinstance(value, list) else value
                      for key, value in turn.items() if key != "conv"}
            asked, after, said = turn.pop("asked"), turn.pop("after_asked", []), turn["text"]
            was = {"pending": turn.get("pending"), "ended": turn.get("ended"), "said": turn.get("said", said),
                   "asked_question": turn.pop("asked_question", ""), "offer": turn.pop("offer", "")}
            # Aid «unopened_app»: the words of the whole turn, the request with the answers to its questions.
            turn["said"] = was["said"] + "\n" + text
            if _aid_on("offer_unanswered"):
                turn["offer"] = was["asked_question"]  # G10: a value only this question said (_offered)
            answered = ANSWERED_NOTE if _aid_on("answer_or_new") else ""
            offer = self._memory_was_off and "memory.enable" in self.wire_to_op.values()
            if self._memory_was_off and _aid_on("memory_off_next") and "memory.enable" in self.wire_to_op.values():
                answered += "\n" + MEMORY_ON_OFFER_NOTE.format(enable=self.wires.name("memory.enable"))
            self._memory_was_off = False
            answer = {"role": "tool", "tool_call_id": asked,
                      "content": text + self._pending_note(pending) + answered + self._unsure_note(unsure or [])
                      + self._ringing_note(ringing)}
            turn["conv"].append(answer)
            turn["dialog"], turn["dialog_press"] = told_dialog(dialog), self._dialog_press(DIALOG_CLOSE_AGAIN_PRESS)
            for later in after:
                turn["conv"].append({"role": "tool", "tool_call_id": later, "content": NOT_RUN})
            turn["text"], turn["answering"], turn["pending"] = text, True, self._waits(pending)
            turn["confirming"] = self._confirming(pending)
            turn["ended"], turn["pending_op"] = self._ended(pending), self._pending_op(pending)
            turn["held_call"] = pending if self._waits(pending) else None
            try:
                return self._decide_answering(request_id, turn, offer)
            except Exception:
                self._take_back(turn["conv"], answer)
                for key in [key for key in turn if key != "conv" and key not in before]:
                    del turn[key]
                turn.update(before)
                raise
        self._close_open_calls()
        self._age_bodies()
        if self._guide is None and self._guide_unsaved is not None:
            self._fold_guide(ended=True)
        doubts = [note for note in (str(m.get("content") or "") for m in self.conversation[-2:])
                  if note.startswith(DOUBT_ASKED)]
        # RUT6 (RUTINAS.md §5 c, the person's own shortcut): with nothing of BAXY waiting for these words and nothing
        # ringing, a turn that is, whole, the phrase of a routine kept as an order is that order: the words the person
        # saved take the turn's place and the model decides them as any other request (form only: the phrase compared).
        own = "baxy.routines" in self.wire_to_op.values()
        # RUT7 (RUTINAS.md §5 d): while BAXY makes a routine with the person, their words are the answer to its question,
        # never a request of their own nor a routine's phrase. A call waiting for a «sí», a doubt just asked, the tool
        # gone or GUIDE_SILENCE_S without an answer leave the guide with nothing saved.
        # RUT9 (REV9 H4): GUIDE_SILENCE_S counts from the last answer that answered (_guide_answered), and words that
        # are another request (Guide.leaves) leave it unsaved: they are this turn, and the model reads that it was not
        # saved (routine_guide.LEFT_NOTE) to say so.
        # F11B (VIVO32): a call whose question already ended (the App's «dropped» or «expired», told once with these
        # words) waits for nothing: the guide's line left it behind, and the words still answer the guide.
        waits = self._waits(pending)
        left = ""
        taken: tuple[Any, ...] | None = None
        if self._guide is not None and (waits or doubts or not own
                                        or time.monotonic() - self._guide_at > GUIDE_SILENCE_S):
            left = "" if waits or doubts or not own else routine_guide.SILENT_NOTE
            dropped = self._guide.dropped()
            self._guide = None
            if left:
                self._fold_guide(closing=dropped)
            self._guide_mark = None
        elif self._guide is not None:
            # RUT14: what is no closed form of the step is read by the model (typed, apart from the conversation);
            # unreadable, the reader decides as before. RUT14B: with something ringing, the reader decides as in the
            # 1.5.2 (the guide stays and ring_answer answers what rings): read as «other», the guide was left after
            # BAXY's question and nothing answered the ring.
            # RUTP1 (VOZ10): words the ear was unsure of are read too, but only to leave the guide or end it unsaved
            # (_guide_read): they never fill the routine or save it. Words the reading says would fill it
            # (GUIDE_ASKS_AGAIN), or any «sí» (RVRUT2 I1: no longer counted as an answer that adds nothing, at any step;
            # GUIDE_YES_AGAIN when it fills nothing), or that
            # came with something ringing, are asked again; any other reading is taken as in a sure turn (RUTP2, blind
            # review B1). With no reading the guide's form decides whether they leave; words it keeps are asked again
            # (Guide.answer with unsure), counted toward leaving at the second when, heard sure, they would answer
            # nothing (RVRUT2 I3). Without it the guide asked «No te oí bien» to every turn after a doubtful word and
            # swallowed the question and the order that followed.
            taken = None if ringing else self._guide_read(self._guide, text, bool(unsure))
            again = taken in (GUIDE_ASKS_AGAIN, GUIDE_YES_AGAIN)
            asks_again = bool(unsure) and (bool(ringing) or again)
            # blind review of RUTP3 D/E (B1, I1): the model's reading said these words fill the routine or are its
            # «sí»: the guide's own form (Guide.answer's trial) never passes over it; which of the two, for its counts
            # (blind review of RUTP3 G)
            read_asks = ("yes" if taken == GUIDE_YES_AGAIN else "fills") if again else ""
            taken = None if again else taken
            if taken[4] if taken is not None else (not asks_again and self._guide.leaves(text, self.routines, self._today())):
                self._log("turn.routine_guide", time.perf_counter(), None, step=self._guide.step, next=None, saved=False,
                          lang=self._guide.lang, left=True)
                # DIAX13: «cancela» and another request in the same words (_asks_more): the request is this turn.
                note = routine_guide.CANCEL_LEFT_NOTE if taken is not None and taken[5] else self._guide.left_note()
                # DIAX13B (INT42's 3 red REM8 tests): leaving a «¿La borro?» or a change, this turn's note already says
                # nothing was deleted or changed (REM8): one note, not two
                creating = self._guide.mode == "create"
                self._guide, left, taken = None, note, None
                self._fold_guide(noted=creating)
        guide = self._guide
        last = self.conversation[-1] if self.conversation else {}
        # Which question BAXY asked is not read from its words: only that its last ones had a «?». DIAX13 (REVX2 DX1-1):
        # read once the guide left is folded, so a question of BAXY from before the guide is never the one asked.
        asked = (last.get("role") == "assistant" and not last.get("tool_calls")
                 and "?" in str(last.get("content") or ""))
        offered = _aid_on("choice_left") and asked
        offered_note = OFFERED_NOTE.replace(OFFERED_HEAD, OFFERED_HEAD + self._ran_last(), 1) if offered else ""
        free = guide is None and not self._rings_told(ringing) and not pending and not doubts and not unsure and own
        # REM6 (REV15 B-1): the turn that left the guide answered its question: no routine's phrase fires in it.
        order = routines.ordered(text, self.routines) if free and not asked and not left else None
        # RUT7: the fixed orders about the routines themselves («crea una rutina», «qué rutinas tengo», «borra la
        # rutina X») are the App's, whole turn only; the one-breath forms («cuando diga X, …») too. DIAX1: also after a
        # question of BAXY (RUT7 left them to the model there, as they might be its answer): after «…¿Quieres algo
        # más?» the 4B opened the guide 3 times of 20, saved the routine in its memory 7 (and promised to do it when
        # the word is said: nothing runs it) and changed a setting nobody asked for 6; the guide saves only with their «sí».
        ordered = routine_guide.heard(text, self.lang) if free and order is None else None
        said_before, self._heard_last = self._heard_last, text
        if ordered is not None and ordered.it:
            # RUT11 (REV11 B-4): «bórrala», «borra la rutina»: the one routine the last exchange named.
            answered = str(last.get("content") or "") if last.get("role") == "assistant" else ""
            ordered = self._routine_meant(ordered, said_before, answered)
        if ordered is not None and ordered.name and ordered.guide is None and self.routines:
            # REM4 (REV14 A-R2): a name two routines answer to («07:00», the name of one with none of its own and the
            # clock of «despertar») is no routine yet: BAXY asks which, by their names, and only then asks or acts.
            several = routine_guide.answering(ordered.name, self.routines)
            if len(several) > 1:
                ask = routine_guide.Guide(lang=routine_guide.lang_of(ordered.lang), step="which", mode="which",
                                          act=ordered.action, targets=tuple(routine_guide._named(r) for r in several),
                                          ids=routine_guide.keyed(several))
                ordered = routine_guide.Order(ordered.action, ordered.lang, guide=ask)
        if (ordered is not None and ordered.name and ordered.guide is None and self.routines
                and ordered.action in ("delete", "disable", "enable")
                and routine_guide.find(ordered.name, self.routines) is None
                and not routine_guide.answering(ordered.name, self.routines)):
            ordered = self._days_named(ordered) or self._clock_named(ordered)
        if ordered is not None and ordered.name and ordered.action == "delete" and self.routines:
            # REM2 (REV13 B-1), INT33F: the name goes to RoutinesHandler as said, which acts on a routine's own name,
            # phrase or clock and on nothing else (a name it does not find is routine_not_found: nothing is done). A
            # deletion by its clock alone («borra la rutina 07:00» for «despertar») is not by its name: BAXY's question
            # first, and only their «sí» deletes; a change already ends in its own «sí».
            found = routine_guide.find(ordered.name, self.routines)
            if found is not None and not routine_guide.by_name(ordered.name, found):
                ask = routine_guide.Guide(lang=routine_guide.lang_of(ordered.lang), step="confirm_all", mode="all",
                                          act=ordered.action, targets=(routine_guide._named(found),),
                                          ids=routine_guide.keyed([found]))
                ordered = routine_guide.Order(ordered.action, ordered.lang, guide=ask)
        if ordered is not None and ordered.action == "run":
            # «ejecuta la rutina X» is saying X.
            order = routines.ordered(ordered.name, self.routines) if not asked else None
            ordered = None if order is not None or asked else ordered
        if order is not None:
            # RUT7: the turn is the order alone, as if they had just said it. RUT6's note in front of it («la persona
            # dijo «X», la frase de una rutina suya…») made the 4B ask back («¿a qué altavoces?») where the same
            # order said directly was done: equal to the direct order 37 of 48 with the note, 47 of 48 without.
            # RUT10: and the model reads this turn alone (_seen): said in the conversation where the guide had just
            # saved it, the same order was done 32 of 48 times (the 4B asked «¿lo cambio ahora?» or told it done with no
            # call), 45 of 48 in a new conversation and 46 of 48 said directly; one note in place of the exchange: 32-33.
            self._log("turn.routine_phrase", time.perf_counter(), None, routine=order[0], order=True)
            text = order[2]
        self._captures_kept = self._waits(pending)  # CAPTURE_GONE: the App keeps them while a call waits for the «sí»
        self._drop_engine_held()
        clock = {"role": "user", "content": self._clock()}
        self.conversation.append(clock)
        # Noche 2026-10-27 (P0, P0.8): what only this turn knows (the call waiting for the «sí», the words the ear was
        # unsure of) is a note of its own after the clock, so the prompt still begins with the clock the wake read into
        # the slot (prefill) without it; as a note («[») it stays out of what the person said (_said, _gist, _founded).
        # Aid «choice_left»: and that they follow BAXY's own question in words (OFFERED_NOTE).
        opened, self._opened_places = self._opened_places, ""
        notes = (("\n" + offered_note if offered else "") + ("\n" + opened if opened else "")
                 + self._pending_note(pending) + self._capture_note() + self._unsure_note(unsure or []) + self._named_note(named)
                 + self._ringing_note(ringing, asked) + ("\n" + left if left else ""))
        if offered and self._memory_was_off and _aid_on("memory_off_next") and "memory.enable" in self.wire_to_op.values():
            notes += "\n" + MEMORY_ON_OFFER_NOTE.format(enable=self.wires.name("memory.enable"))
        offer = asked and self._memory_was_off and "memory.enable" in self.wire_to_op.values()
        self._memory_was_off = False
        if notes := notes.lstrip("\n"):
            self.conversation.append({"role": "user", "content": notes})
        request = {"role": "user", "content": text}
        self.conversation.append(request)
        try:
            self._trim()
            if _aid_on("clock_omitted"):
                clock["content"] = ""  # PERF3: not a clock that already says the profile's line (_clock)
                clock["content"] = self._clock()  # the bodies as the trim left them
            # Review 2026-10-22: a text that alone does not fit beside the prefix (a pasted log) failed the turn whole
            # and wordless, as only earlier turns can be trimmed: it keeps its start, halved until it fits, and the cut
            # is said where the model reads it.
            keep = len(text)
            while keep > CUT_TEXT_FLOOR and not self._fits(self._turn_sizes()):
                keep //= 2
                request["content"] = text[:keep] + CUT_TEXT.format(n=len(text) - keep)
            # ALR10 (VIVO19 R19-1): the rings told in the turn whose words asked, for the closed question (_ring_not_asked).
            was_ringing = (turn or {}).get("ring_ids") or set() if asked else set()
            self._turn = {"conv": self.conversation, "queue": [], "awaiting": None, "text": text, "said": text,
                          "pending": self._waits(pending), "ended": self._ended(pending), "answering": bool(doubts),
                          "answering_other": any(DOUBT_OTHER_ASKED in note for note in doubts),
                          "confirming": self._confirming(pending), "pending_op": self._pending_op(pending),
                          "held_call": pending if self._waits(pending) else None,
                          "agreement": bool(self._waits(pending) and pending.get("agreement")),  # type: ignore[union-attr]
                          "front": self._front_window(front), "in_front": front or {}, "named_windows": named or [],
                          "ringing": self._rings_told(ringing), "alone": clock if order is not None else None,
                          "asked_words": str(last.get("content") or "") if asked else "",
                          "ring_ids": self._ring_ids(ringing), "asked_while": was_ringing, "began": clock,
                          "dialog": told_dialog(dialog), "dialog_press": self._dialog_press(DIALOG_CLOSE_AGAIN_PRESS)}
            # ALR4 (owner's exception, ring_answer): with something ringing and nothing of BAXY waiting for these words
            # (a «sí» or one that just went unanswered, its doubt's question), and no word the ear was unsure of, a short
            # acknowledgement answers what rings before the model is asked. ALR5 (M1, REV_MENTE): nor after a question in
            # BAXY's last words, whatever the pieces: «¿Para qué hora?» → «Para las dos» stopped what rang and «¿En
            # cuántos minutos?» → «10 minutos» snoozed it, with no model. The rule compares form and cannot tell an
            # answer from an order.
            answer = (ring_answer.heard(text) if self._turn["ringing"] and (not asked or guide is not None)
                      and not pending and not doubts and not unsure and "schedule.alarms" in self.wire_to_op.values()
                      else None)
            if answer is not None:
                return self._ring_answered(request_id, self._turn, answer, ringing or [])
            if guide is not None:
                return self._guide_answered(request_id, self._turn, guide, text, bool(unsure), taken, read_asks)
            if ordered is not None:
                return self._routine_ordered(request_id, self._turn, ordered)
            # RUT1 (RUTINAS.md §5 b, the person's own shortcut): with nothing of BAXY waiting for these words and nothing
            # ringing, a turn that is, whole, the phrase of a routine the person saved runs it without the model.
            fired = (routines.fired(text, self.routines) if order is None and not self._turn["ringing"] and not asked
                     and not left and not pending and not doubts and not unsure and "baxy.routines" in self.wire_to_op.values()
                     else None)
            if fired is not None:
                return self._routine_fired(request_id, self._turn, fired)
            # REM6 (REV15 B-3): the phrase of a routine turned off is the person's own words, as if it were not there
            # (rem5 asked «¿La activo?» instead, and a phrase that is an order of its own, «sube el volumen», was never done).
            return self._decide_answering(request_id, self._turn, offer)
        except Exception:
            self._take_back(self.conversation, clock)
            self._turn = None
            raise

    def _fold_guide(self, ended: bool = False, noted: bool = True, closing: str = "") -> None:
        """DIAX13 (the owner's F5, 16-11; REVX2 DX1-1): a guide that ends unsaved leaves in the conversation what
        happened, not its exchange. BAXY's fixed questions, which the model never wrote, read as its own words: with
        them in front of it the 4B answered four requests for a new conversation with the routine (DIAX1, 0 of 10), and
        with the words that opened it still there it said «Nuevo chat iniciado» with no call (DIAX13 v2, 0 of 8). So
        the conversation goes back to before the turn that opened it (DIAX1, 386f8050c), unless a call of that turn
        ran (REVX2 DX1-2): then from the guide's first words on. When what BAXY said right before that turn was a
        question («¿Quieres que los borre?»), the person's words that set it aside stay too, and those that ended the
        guide: cut with the turn, a «sí» to «Listo, lo dejo…» was read as that question's yes (the folder emptied 5 of 5,
        v3), and a note saying it was left unanswered had «sí sí» answered «Publicaré la reseña…» (v4). ENDED_NOTE takes
        the exchange's place, so that question is never the last thing BAXY said when the person speaks (DIAX1 cut
        there and the note of BAXY's own question followed: DX1-1). Left by other words or by its silence, this turn's
        note says too that it was not saved; ended in its own words («cancela», «no» to «¿La guardo?»), the sentence
        the person heard then stays BAXY's last words. Dropped by its silence (REVX2 D13-1), nobody heard an end and no
        sentence of BAXY followed the fold: the offer before the guide was again its last words, and a late «sí» read
        after it. So `closing`, the guide's sentence of what it did («Lo dejé sin terminar…»), true then, takes that
        place. `noted` False: this turn's own note says it already (REM8's «no se borró nada»), so ENDED_NOTE is left
        out and the model reads one note, not two."""
        mark, ending, self._guide_mark, self._guide_unsaved = self._guide_mark, self._guide_unsaved, None, None
        began, first = mark if mark is not None else (None, None)
        at = next((i for i, m in enumerate(self.conversation) if m is first), None)
        if at is None:
            return
        start = next((i for i, m in enumerate(self.conversation[:at]) if m is began), at)
        own = self.wires.name("baxy.routines")
        ran = any(call["function"]["name"] != own for m in self.conversation[start:at] for call in m.get("tool_calls") or [])
        above = self.conversation[start - 1] if start > 0 else {}
        asked = above.get("role") == "assistant" and not above.get("tool_calls") and "?" in str(above.get("content") or "")
        said = [m for m in self.conversation[at:] if m.get("role") == "assistant" and not m.get("tool_calls")]
        words = [m for m in self.conversation[at:] if m is ending]
        del self.conversation[at if ran or asked else start:]
        if noted:
            self.conversation.append({"role": "user", "content": routine_guide.ENDED_NOTE})
        if ended and len(said) > 1:
            self.conversation += [*(words if asked else []), said[-1]]
        elif closing:
            self.conversation.append({"role": "assistant", "content": closing})

    @staticmethod
    def _take_back(conv: list[dict[str, Any]], first: dict[str, Any]) -> None:
        """Remove `first` (that very message) and everything after it."""
        del conv[next(i for i, m in enumerate(conv) if m is first):]

    def _decide_answering(self, request_id: Any, turn: dict[str, Any], offer: bool) -> dict[str, Any]:
        """SIS3: the person's words after a call that waits for their «sí» (the App says so, asked before them), or after
        BAXY's question offering what a result offered (memory_disabled: memory_enable, TPV3), are read first by their
        own closed question (_their_answer). For the waiting call, a yes is their answer, given to it as the model's
        confirm_pending would be; a no or anything else is the model's turn as any other, where its own confirm_pending
        yes is not their yes (NOT_THEIR_YES) and its no or unclear still answer (the App drops a call its next line leaves
        behind). SIS3, banco: given for them, «no» also dropped the questions read as one («¿y eso qué significa…?», «wait,
        is that safe?»: 3 of 3), with no answer to what they asked. For the offer, only a yes lets the App take that call
        as their answer (theirYes on its step, NativeTurnLoop.TakesTheOffer)."""
        turn.pop("their_answer", None)
        turn.pop("their_yes", None)
        turn.pop("unnamed_yes", None)
        if turn.get("pending") and turn.get("confirming"):
            started = time.perf_counter()
            # AUT2: an update held for a new agreement: accept is their yes; read and open go to the App as their answer.
            answer = (self._agreement_answer(turn) if turn.get("agreement")
                      else "yes" if self._label_said(turn, started)
                      else self._their_answer(turn, turn.get("pending_op"), unread=UNREAD_ANSWER))
            # SEG2 (RVS1 B-1): a label of one word said as it is, which the closed question read as neither a yes nor a no.
            answer = ("yes" if answer == "other" and self._label_said(turn, started, read=True)
                      else "other" if answer == UNREAD_ANSWER else answer)
            unnamed = self._yes_unnamed(turn) if answer == "yes" else None
            if unnamed is not None:
                # GUA10: a yes that does not reach this press (UNNAMED_YES) is the model's turn as any other words: its
                # own confirm_pending yes reads why (NOT_NAMED_YES) and nothing runs.
                turn["unnamed_yes"], answer = unnamed, "other"
                self._tell_unnamed(turn, *unnamed)
                self._log("turn.yes_unnamed", started, None, text=None if turn.get("private") else turn["text"],
                          kind="yes_unnamed", label=unnamed[0], why=unnamed[1], operation=turn.get("pending_op"),
                          arguments=None, content=None)
            turn["their_answer"] = answer
            if answer in ("yes", "read", "open"):
                call = {"id": self._new_id("call"), "wire": CONFIRM["function"]["name"], "arguments": {"answer": answer}}
                turn["conv"].append({"role": "assistant", "content": "", "tool_calls": [{
                    "id": call["id"], "type": "function",
                    "function": {"name": call["wire"], "arguments": json.dumps(call["arguments"])}}]})
                # AUT2 (revisión ciega): read and open are not their yes: a confirm_pending yes of the model's after the
                # agreement was read in this same turn is still not theirs (NOT_THEIR_YES).
                if answer == "yes":
                    turn["their_yes"] = CONFIRM_OPERATION
                return self._result(request_id, turn, call, None, "turn.decide", started, "")
        elif offer and self._their_answer(turn, "memory.enable") == "yes":
            turn["their_yes"] = "memory.enable"
        return self._next(request_id, "turn.decide", turn)

    @staticmethod
    def _yes_unnamed(turn: dict[str, Any]) -> tuple[str, str, str, str] | None:
        """GUA10: why the person's yes, as the closed question read it, does not reach the waiting press: (its label,
        UNNAMED_YES's kind, the other button named, NAMED_YES_WHAT's kind); None when it does. Only for a press that
        cannot be undone (the App's «cannotBeUndone») or a button of the application's dialog the App says is waiting
        (turn «dialog»); any other waiting call, or one with no label (a key with nothing under it), is read as before.
        By form: their words are not, word for word, another button of the waiting dialog (GUA10C, RVT18 B1 b); what
        cannot be undone runs only on their saying its label itself (GUA10C, UNNAMED_YES's comment); any other button of
        the dialog, on a yes to BAXY's last words that name its label as written, with its capitals, bounded (not inside a
        longer word), and no other button of the dialog between quotes."""
        press = Mind._held_press(turn)
        if press is None:
            return None
        label, what, buttons = press
        named = _LABEL_WORDS.findall(Mind._fold_quotes(label))
        said = str(turn.get("text") or "")
        words = _LABEL_WORDS.findall(Mind._fold_quotes(said))
        other = next((b for b in buttons if _LABEL_WORDS.findall(Mind._fold_quotes(b)) not in (named, [])
                      and words == _LABEL_WORDS.findall(Mind._fold_quotes(b))), None)
        if other is not None:
            return label, "button", other, what
        if what == "undone":
            return None if Mind._said_as(said) == Mind._said_as(label) else (label, "label", "", what)
        # GUA10C, measured (HB): «¿Quieres cancelar los cambios?» → «sí» pressed «Cancelar»: the verb is not the button.
        # As written is with its capitals (the model reads «names «Cancelar» as written»).
        if not Mind._names(Mind._fold_quotes(Mind._asked(turn), keep_case=True), Mind._fold_quotes(label, keep_case=True)):
            return label, "unnamed", "", what
        asked = Mind._fold_quotes(Mind._asked(turn))
        for other in buttons:
            if _LABEL_WORDS.findall(Mind._fold_quotes(other)) != named and any(
                    f"{o}{Mind._fold_quotes(other)}{c}" in asked for o, c in (("«", "»"), ('"', '"'))):
                return label, "others", other, what
        return None

    def _label_said(self, turn: dict[str, Any], started: float, read: bool = False) -> bool:
        """GUA10C, measured (HG, 4B): their words are, as written, the label of the waiting press that cannot be undone,
        the confirmation its held result asked for (NativeTurnLoop.UndoneLabel). Their yes by form: the closed question
        read the Spanish «No guardar», which starts with «No», as a no (5 of 6). SEG1 (RVG14 B1): before the closed
        question, only a label of more than one word; one word said alone has the very form of a closed answer («No» of
        «Sí / No / Cancelar», marked by the model, and «no» to «¿Cierro sin guardar?» pressed it). SEG2 (RVS1 B-1): so a
        label of one word is said only ``read``, after the closed question read their words and found neither a yes nor
        a no («Descartar», «Eliminar», «Discard» said as they are still press, as in cand-166); what it reads as a no is
        a no, and what it could not read presses nothing (in doubt nothing runs)."""
        press = self._held_press(turn)
        if (press is None or press[1] != "undone" or (len(_LABEL_WORDS.findall(self._fold_quotes(press[0]))) < 2) != read
                or self._said_as(str(turn.get("text") or "")) != self._said_as(press[0])):
            return False
        self._log("turn.their_answer", started, None, text=None if turn.get("private") else turn["text"], kind="yes",
                  read="label_after_other" if read else "label", operation=turn.get("pending_op"), arguments=None,
                  content=None)
        return True

    @staticmethod
    def _said_as(text: str) -> str:
        """GUA10C: words as said, to compare with a label: Mind._fold_quotes, without the marks around them
        (_SAID_WRAPPING); the marks inside stay («no, guardar» is not «no guardar»)."""
        return Mind._fold_quotes(text).strip(_SAID_WRAPPING)

    @staticmethod
    def _held_press(turn: dict[str, Any]) -> tuple[str, str, tuple[str, ...]] | None:
        """GUA10: the waiting press whose yes is tied to its label (its label, NAMED_YES_WHAT's kind, the waiting
        dialog's buttons): one the App says cannot be undone, or a button of the dialog it says is waiting; None for any
        other waiting call, or one with no label (a key with nothing under it)."""
        held = turn.get("held_call")
        arguments = held.get("arguments") if isinstance(held, dict) else None
        label = next((str(arguments[key]).strip() for key in ("label", "choose", "onto")
                      if isinstance(arguments, dict) and isinstance(arguments.get(key), str) and arguments[key].strip()),
                     "")
        named = _LABEL_WORDS.findall(Mind._fold_quotes(label))
        buttons = tuple(str(b) for b in (getattr(turn.get("dialog"), "buttons", ()) or ()))
        undone = isinstance(held, dict) and held.get("cannotBeUndone") is True
        button = next((b for b in buttons if _LABEL_WORDS.findall(Mind._fold_quotes(b)) == named), None)
        if not label or not (undone or button is not None):
            return None
        # GUAR1 (RVP13 R1): a button of the dialog is named as the dialog writes it, not as the model's call spelt it
        # («no» for «No» fits the middle of any negation).
        return (label, "undone", buttons) if undone or button is None else (button, "dialog", buttons)

    def _tell_unnamed(self, turn: dict[str, Any], label: str, why: str, other: str, what: str) -> None:
        """GUA10: the waiting call's note in this turn (Mind._pending_note) says instead that their yes does not reach the
        press (UNNAMED_YES_NOTE), so the model reads it with their words, before any call of its own."""
        held = turn.get("held_call")
        usual = self._pending_note(held).strip()
        if not usual:
            return
        arguments = held.get("arguments") if isinstance(held, dict) else None  # type: ignore[union-attr]
        told = UNNAMED_YES_NOTE.format(
            wire=self.wires.name(str(held["operation"])),  # type: ignore[index]
            shown=json.dumps(arguments, ensure_ascii=False) if isinstance(arguments, dict) else "",
            what=UNNAMED_YES_WHAT_ES[what], why=UNNAMED_YES_ES[why].format(label=label, other=other),
            how=UNNAMED_YES_HOW_ES[what].format(label=label))
        for message in reversed(turn["conv"]):
            if message.get("role") == "user" and usual in str(message.get("content") or ""):
                message["content"] = str(message["content"]).replace(usual, told)
                return

    @staticmethod
    def _fold_quotes(text: str, keep_case: bool = False) -> str:
        """Lowercase (unless ``keep_case``), one space, and the quotes in two shapes: «» for the angled and curly doubles,
        ' for the singles."""
        text = " ".join(text.split())
        text = text if keep_case else text.casefold()
        return text.translate(str.maketrans({"“": "«", "”": "»", "‘": "'", "’": "'"}))

    @staticmethod
    def _names(text: str, label: str) -> bool:
        """Whether ``text`` holds ``label`` as written, not as a piece of a longer word («No guardar» is not in «No
        guardas»). GUAR3 (RVL1 B3), by form: a capital that grammar gives to the first word of a sentence is no mark of a
        name, so an occurrence that opens a sentence counts only between quotes: «¿No guardas el documento?» does not
        name the button «No», «¿Pulso «No»?» and «¿Pulso Cancelar?» do."""
        start = text.find(label)
        while start >= 0:
            end = start + len(label)
            if (start == 0 or not text[start - 1].isalnum()) and (end == len(text) or not text[end].isalnum()):
                if Mind._quoted(text, start, end) or not Mind._opens_a_sentence(text, start):
                    return True
            start = text.find(label, start + 1)
        return False

    @staticmethod
    def _quoted(text: str, start: int, end: int) -> bool:
        """GUAR3: whether ``text[start:end]`` has a pair of quotes right around it (Mind._fold_quotes' shapes)."""
        return start > 0 and end < len(text) and (text[start - 1], text[end]) in (("«", "»"), ('"', '"'), ("'", "'"))

    @staticmethod
    def _opens_a_sentence(text: str, start: int) -> bool:
        """GUAR3: whether what is at ``start`` is the first word of a sentence: nothing before it (but spaces and quotes),
        or a full stop, «?», «!», «¿», «¡» or a line break."""
        before = text[:start].rstrip(" \t\"'«“‘(")
        return not before or before[-1] in ".?!¿¡\n"

    def _agreement_answer(self, turn: dict[str, Any]) -> str:
        """AUT2: what the person's last words do with the new license agreement an update waits for, as the model reads
        them in one closed question that holds only BAXY's last words and theirs (AGREEMENT_ANSWER_NOTE): yes (they accept
        it), read, open, no or other. Other when it cannot be read: in doubt nothing is accepted."""
        started = time.perf_counter()
        note = AGREEMENT_ANSWER_NOTE.format(asked=" ".join(self._asked(turn).split())[-THEIR_ANSWER_ASKED:],
                                            said=" ".join(str(turn["text"]).split()))
        body = {"messages": [{"role": "system", "content": AGREEMENT_ANSWER_SYSTEM}, {"role": "user", "content": note}],
                "max_tokens": 4, "grammar": AGREEMENT_ANSWER_GRAMMAR, "chat_template_kwargs": {"enable_thinking": False},
                "temperature": 0.0, "top_p": 0.8, "top_k": 20, "min_p": 0.0, "seed": self.seed}
        reply, failure = None, None
        try:
            reply = self.server.ask_apart(body)
            read = str(reply["choices"][0]["message"].get("content") or "").strip()
        except (urllib.error.URLError, OSError, KeyError, IndexError, TypeError, ValueError) as error:
            read, failure = "", type(error).__name__
        kind = closed_word(read, AGREEMENT_ANSWER_KINDS)
        if kind is None:
            failure = failure or "unreadable"
        answer = AGREEMENT_ANSWER_KINDS.get(kind or "", "other")
        says = None
        if answer == "yes":
            # Only an answer that itself says they accept it is their acceptance (AGREEMENT_SAYS_NOTE).
            body = {**body, "messages": [{"role": "system", "content": AGREEMENT_SAYS_SYSTEM},
                                         {"role": "user", "content": AGREEMENT_SAYS_NOTE.format(
                                             asked=" ".join(self._asked(turn).split())[-THEIR_ANSWER_ASKED:],
                                             said=" ".join(str(turn["text"]).split()))}],
                    "grammar": AGREEMENT_SAYS_GRAMMAR}
            try:
                says = str(self.server.ask_apart(body)["choices"][0]["message"].get("content") or "").strip()
            except (urllib.error.URLError, OSError, KeyError, IndexError, TypeError, ValueError) as error:
                says, failure = "", type(error).__name__
            if closed_word(says, ("yes", "no")) != "yes":
                answer = "other"
        self._log("turn.agreement_answer", started, reply, text=None if turn.get("private") else turn["text"], kind=answer,
                  read=read or None, says=says, operation="baxy.update", arguments=None, content=None,
                  **({"failure": failure} if failure else {}))
        return answer

    @staticmethod
    def _asked(turn: dict[str, Any]) -> str:
        """BAXY's last words before the person's, as the closed questions quote them (its ask_user question if any)."""
        for message in reversed(turn["conv"][:-1]):  # the last is the person's (their words, or the answer to ask_user)
            if message.get("role") != "assistant":
                continue
            asked = next(
                (str(json.loads(call["function"].get("arguments") or "{}").get("question") or "")
                 for call in message.get("tool_calls") or [] if call["function"]["name"] == ASK_USER["function"]["name"]),
                "").strip() or str(message.get("content") or "").strip()
            if asked:
                return asked
        return ""

    def _their_answer(self, turn: dict[str, Any], operation: str | None, unread: str = "other") -> str:
        """SIS3: whether the person's last words are a yes to what BAXY asked, as the model reads them in one closed
        question that holds only BAXY's last words and theirs (THEIR_ANSWER_NOTE), apart from the conversation: yes, no
        or other. Other when it cannot be read (the server failed or wrote something else): in doubt nothing runs;
        ``unread`` instead, for a caller that tells the two apart (SEG2: Mind._label_said)."""
        started = time.perf_counter()
        conv = turn["conv"]
        asked = ""
        for message in reversed(conv[:-1]):  # the last is the person's (their words, or the answer to ask_user)
            if message.get("role") != "assistant":
                continue
            # REM2 (REV13 A-3): with an ask_user, the App publishes only its question; the words beside it («Encontré
            # la página del museo.») were never heard, and read as BAXY's question they turned a clear «dale» into other.
            asked = next(
                (str(json.loads(call["function"].get("arguments") or "{}").get("question") or "")
                 for call in message.get("tool_calls") or [] if call["function"]["name"] == ASK_USER["function"]["name"]),
                "").strip() or str(message.get("content") or "").strip()
            if asked:
                break
        private = bool(turn.get("private")) or str(operation or "").startswith("memory.")
        return self._answer_read(asked, str(turn["text"]), operation, private, started, unread)

    def _answer_read(self, asked: str, said: str, operation: str | None, private: bool, started: float,
                     unread: str = "other") -> str:
        """SIS3's closed question itself: BAXY's last words and the person's, apart from the conversation. RUT14: also
        asked for the «sí» to «¿La guardo?» when the guide's own list of yeses does not have their words."""
        note = THEIR_ANSWER_NOTE.format(asked=" ".join(asked.split())[-THEIR_ANSWER_ASKED:],
                                        said=" ".join(said.split()))
        body = {"messages": [{"role": "system", "content": THEIR_ANSWER_SYSTEM}, {"role": "user", "content": note}],
                "max_tokens": 4, "grammar": THEIR_ANSWER_GRAMMAR, "chat_template_kwargs": {"enable_thinking": False},
                "temperature": 0.0, "top_p": 0.8, "top_k": 20, "min_p": 0.0, "seed": self.seed}
        reply, failure = None, None
        try:
            reply = self.server.ask_apart(body)
            read = str(reply["choices"][0]["message"].get("content") or "").strip()
        except (urllib.error.URLError, OSError, KeyError, IndexError, TypeError, ValueError) as error:
            read, failure = "", type(error).__name__
        kind = closed_word(read, THEIR_ANSWER_KINDS)
        if kind is None:
            failure = failure or "unreadable"
        answer = THEIR_ANSWER_KINDS.get(kind or "", "other")
        self._log("turn.their_answer", started, reply, text=None if private else said, kind=answer,
                  read=read or None, operation=operation, arguments=None, content=None,
                  **({"failure": failure} if failure else {}))
        return unread if kind is None else answer

    def _rings_said(self, wire: str, observation: str) -> str:
        """RUT15: what a repeating alarm or reminder just set will do, from its result (RINGS_REPEAT), and with a title
        that repeats every day, that a text said on some days is a routine; nothing for any other result."""
        try:
            facts = json.loads(observation)
        except json.JSONDecodeError:
            return ""
        shown = facts.get("observed") if isinstance(facts, dict) and isinstance(facts.get("observed"), dict) else {}
        every = {"daily": EVERY_DAY, "hourly": EVERY_HOUR}.get(str(shown.get("recurrence")))
        if self.wire_to_op.get(wire) != RING_TOOL or facts.get("status") != "completed" or every is None:
            return ""
        title = " ".join(str(shown.get("title") or "").split())
        clock = str(shown.get("dueLocal") or "")[11:16]
        clock = clock[1:] if clock.startswith("0") else clock
        words = (RING_WORDS_ALARM if shown.get("kind") == "alarm" else RING_WORDS_REMINDER if title
                 else RING_WORDS_UNTITLED).format(title=title, clock=clock).rstrip(": ")
        routine = (ROUTINE_SAID.format(tool=self.wires.name("baxy.routines"))
                   if title and every is EVERY_DAY and "baxy.routines" in self.wire_to_op.values() else "")
        return RINGS_REPEAT.format(words=words, every=every) + routine

    def _routines_beside(self, wire: str, arguments: Any, said: str = "") -> str:
        """INT36G: beside the result of a schedule_alarms call that does not create one, the person's routines at a
        time by what they are (routine_guide._item) and the tool that changes, turns off and deletes them; nothing
        otherwise.
        INT37B: a time written in their words (``said``, digits) that is one routine's own is said after them."""
        if self.wire_to_op.get(wire) != RING_TOOL or "baxy.routines" not in self.wire_to_op.values():
            return ""
        try:
            action = json.loads(arguments or "{}").get("action")
        except (json.JSONDecodeError, AttributeError):
            return ""
        timed = [r for r in self.routines or [] if isinstance(r, dict) and isinstance(r.get("trigger"), dict)
                 and r["trigger"].get("at")][:routine_fill.MOST_HAVE]
        if action == "create" or not timed:
            return ""
        lang = routine_guide.lang_of(self.lang)
        items = "; ".join(f"«{routine_guide._named(r)}»: {routine_guide._item(r, lang)}" for r in timed)
        written = {f"{int(hour):02d}:{minute}" for hour, minute in CLOCK_WRITTEN.findall(said or "")}
        at_said = [r for r in timed if r["trigger"]["at"] in written]
        return ROUTINES_BESIDE.format(tool=self.wires.name("baxy.routines"), items=items) + (
            ROUTINE_AT_SAID.format(clock=at_said[0]["trigger"]["at"], name=routine_guide._named(at_said[0]))
            if len(at_said) == 1 else "")

    def _routine_lines(self) -> list[tuple[str, str]]:
        """RUT14: what the person and BAXY said since the last routine BAXY saved, changed or deleted (the conversation
        the routine being made is in), oldest first: their words and BAXY's, never a note «[…]» nor a result."""
        lines: list[tuple[str, str]] = []
        for message in reversed(self.conversation):
            done = False
            for call in message.get("tool_calls") or []:
                if self.wire_to_op.get(call["function"]["name"]) == "baxy.routines":
                    try:
                        done = done or bool(json.loads(call["function"].get("arguments") or "{}").get("action"))
                    except (json.JSONDecodeError, AttributeError):
                        pass
            if done:
                break
            content = message.get("content")
            if message.get("role") in ("user", "assistant") and isinstance(content, str) and content.strip() \
                    and not content.startswith("["):
                lines.append((str(message["role"]), content))
        return lines[::-1]

    def _routine_read(self, guide: routine_guide.Guide, text: str, asked: str,
                      closed: bool = False) -> routine_fill.Read | None:
        """RUT14: the fields of the routine being made as the model reads them from what the person said, in one closed
        question apart from the conversation whose answer is typed (routine_fill: SCHEMA as response_format, the same
        for the product's model and for one by API), each value then checked against the person's own words
        (routine_fill.checked). None when it cannot be read (the server failed or wrote something else): then nothing
        is taken from it and the guide goes on as its reader says.
        RUT15: asked after the conversation as the server holds it (the system text, the tools and the conversation,
        as a decision sends them, and the question as one more message), the way title_of asks: the server reads only
        what is new since its last request and nothing is set aside. Apart from the conversation (ask_apart) the slot's
        state was saved and restored around it, 1.3 s of every answer to the guide in Esencial and 2.4 s in Completo
        on the RTX 3060 of the measurements; and the next decision reads again only from the slot's last checkpoint
        before the question (a hybrid model's: llama-server's context checkpoints, -ctxcp).
        FILA11: ``closed``, a text the model gave was refused by the check of their words: t is read closed to their
        words (routine_fill.theirs_pattern). The model's answer as written goes in the row, which keeps it only where the
        trace keeps words (TRACE_FACTS): live, whether a text was refused or not written was unknown."""
        started = time.perf_counter()
        lines = self._routine_lines()
        if lines and lines[-1] == ("user", text):
            lines.pop()   # the words being read, when they are already in the conversation
        reply, failure, fields, written = None, None, None, None
        body = routine_fill.body(lines, text, guide, asked, self.seed, closed)
        body.update(messages=[{"role": "system", "content": self._system()}, *self._history(self.conversation),
                              *body["messages"]], tools=self.tools, tool_choice="none")
        try:
            reply = self.server.chat(body, timeout=ROUTINE_READ_SECONDS)
            written = routine_fill.written_of(reply)
            fields = routine_fill.parsed(reply, guide)
        except (urllib.error.URLError, OSError, KeyError, IndexError, TypeError, ValueError) as error:
            failure = type(error).__name__
        if fields is None:
            self._log("turn.routine_read", started, reply, kind=None, lang=guide.lang, failure=failure or "unreadable",
                      answer=written, closed=closed)
            return None
        read = routine_fill.checked(fields, [words for who, words in lines if who == "user"] + [text], guide.when.days)
        self._log("turn.routine_read", started, reply, kind=read.does, lang=guide.lang, answer=written, closed=closed)
        return read

    def _message_written(self, turn: dict[str, Any], call: dict[str, Any]) -> dict[str, Any]:
        """Aid «message_text», MSG1: a call that sends or leaves written a text for someone (message_text.WRITES) goes
        with that text as the model writes it in one closed question apart from the decision (message_text.body),
        asked after the conversation as the server holds it, as _routine_read asks: in direct speech, as the person
        would write it, with nothing they did not give. A number, hour, date, name or address of it that neither the
        person's words nor the conversation carry goes back to the model as data, once; still there, unreadable, or
        words dictated as they go (the model's «e», or a text in quotes by form), the decision's own text goes.
        MSG1B: off unless BAXY_MSG1_REDACTA is «1». Measured blind on 40 held-out orders (seed 0), the 4B's text here
        was at times «yes» or «no» (an email, a reply, a message to a person) or the whole order, with BAXY's question
        quoting another text: a send that is not what the person was asked about (INFORME_MSG1 §3)."""
        # By wire name: a mind with no catalog yet knows only the wire (as _unsaid_file).
        name = next((op for op in message_text.WRITES if self.wires.name(op) == call["wire"]), None)
        text = call["arguments"].get("text")
        if (name is None or turn.get("beat") or not isinstance(text, str) or not text.strip()
                or os.environ.get("BAXY_MSG1_REDACTA") != "1" or not _aid_on("message_text")):
            return call
        said = str(turn.get("said") or turn.get("text") or "")
        started = time.perf_counter()
        if message_text.quoted(said, text):
            self._log("turn.message_text", started, None, kind="quoted", operation=name)
            return call
        sources = [str(m.get("content") or "") for m in turn["conv"]
                   if m.get("role") in ("user", "assistant", "tool") and isinstance(m.get("content"), str)
                   and not (m.get("role") == "user" and str(m.get("content")).startswith("["))]
        sources += [said, *message_text.theirs(call["arguments"])]
        unsaid: list[str] = []
        for _ in range(2):
            reply, failure, written = None, None, None
            body = message_text.body(name, call["arguments"], said, unsaid, self.seed)
            body.update(messages=[{"role": "system", "content": self._system()}, *self._history(turn["conv"]),
                                  *body["messages"]], tools=self.tools, tool_choice="none")
            try:
                reply = self.server.chat(body, timeout=ROUTINE_READ_SECONDS)
                written = message_text.parsed(reply, name)
            except (urllib.error.URLError, OSError, KeyError, IndexError, TypeError, ValueError) as error:
                failure = type(error).__name__
            if written is None or written.exact:
                kind = "exact" if written is not None else "unreadable"
                self._log("turn.message_text", started, reply, kind=kind, operation=name, failure=failure)
                return call
            unsaid = message_text.unsaid(f"{written.subject}\n{written.text}", sources)
            if not unsaid:
                arguments = {**call["arguments"], "text": written.text}
                if name in message_text.MAIL:
                    arguments["subject"] = written.subject
                self._log("turn.message_text", started, reply, kind="written", operation=name)
                return {**call, "arguments": arguments}
        self._log("turn.message_text", started, reply, kind="unsaid", operation=name,
                  unsaid=None if turn.get("private") else unsaid)
        return call

    def _guide_read(self, guide: routine_guide.Guide, text: str, unsure: bool = False) -> tuple[Any, ...] | str | None:
        """RUT14: the person's words to a question of the guide that makes a routine, when they are no closed form of
        its step (Guide.closed), as the model reads them: (the guide after them, what BAXY says, the create to propose,
        whether it ended, whether they leave it). The yes to «¿La guardo?» is SIS3's closed question's, on that
        exchange alone (_answer_read). None: the reader decides (a closed form, or the model could not be read).
        RUTP1: ``unsure``, the ear doubted a word of them: they never fill the routine or save it (take gets no yes).
        A reading that ends the guide with nothing saved («no» to «¿La guardo?», «cancela») or leaves it (another
        request) is taken. One that would fill the routine is GUIDE_ASKS_AGAIN, and a «sí» that fills nothing
        GUIDE_YES_AGAIN: the guide asks again («No te oí bien»). A «sí» is the model's reading «yes» at any step, or at «¿La guardo?» an answer carrying
        nothing (Read.bare) that SIS3's closed question, asked as in a sure turn only to tell, calls «yes» (RVRUT2 I1).
        RUTP2 (blind review B1): any other, an answer that changes nothing (a «no» outside «¿La guardo?» too, RVRUT2
        I2), is taken as in a sure turn (asked again once with what there is, then RUT14B's «No la guardé.» at «¿La
        guardo?» or the model's turn elsewhere); judged by Guide.leaves's form only when heard with doubt, the model's
        reading was passed over for the words' form."""
        if guide.closed(text, self.routines):
            return None
        asked = guide.question()
        read = self._routine_read(guide, text, asked)
        if read is None:
            return None
        after = dataclasses.replace(guide)
        heard: list[str] = []

        def told() -> str:
            # RVRUT2 I1 a: heard with doubt, SIS3's closed question on an answer that carries nothing (Read.bare) is
            # asked where a sure turn asks it, only to tell whether it was the «sí»; it never saves (no "yes" to take)
            heard.append(self._answer_read(asked, text, "baxy.routines", False, time.perf_counter()))
            return "unsure"

        said, arguments, ended, left = after.take(
            read, self.routines, self._today(),
            (told if read.does == "answer" else None) if unsure
            else lambda: self._answer_read(asked, text, "baxy.routines", False, time.perf_counter()))
        if unsure and (read.does == "yes" or heard == ["yes"]):
            # a «sí» from doubtful words, the model's reading or the closed question's, never saves and is asked again,
            # looked at before take's «left» (RVRUT2 I1 b: the second answer in a row outside «¿La guardo?» left the
            # guide with it) and before the count of answers that add nothing (RUT14B; RVRUT1 I1; RVRUT2 I1 a: «pues
            # dale, como quieras», read as an answer carrying nothing, ended the guide «No la guardé.»)
            return GUIDE_ASKS_AGAIN if after._state() != guide._state() else GUIDE_YES_AGAIN
        if unsure and not left:
            # An answer that carries nothing (Read.bare) and the closed question does not call a «sí» is not asked
            # again for ever: orders read so were the ones swallowed in VOZ10; as in a sure turn it is asked once and
            # the second ends it unsaved. A «no» is an answer too: at «¿La guardo?» take ends the guide with it, and
            # elsewhere it is counted as in a sure turn (RVRUT2 I2: asked again, it kept the guide asking «No te oí bien»
            # while the ear doubted). A «cancel» always ends the guide (take).
            about = after._state() != guide._state()
            if about and not (ended and arguments is None):
                return GUIDE_ASKS_AGAIN
        more = read.does == "cancel" and ended and arguments is None and not left and self._asks_more(text)
        if more:
            said, left = "", True
        return after, said, arguments, ended, left, more

    def _asks_more(self, text: str) -> bool:
        """DIAX13 (the owner's F5; DIAX1's held-out: «Cancela eso. Oye, ¿qué hora es?», «Ya no, cancela, mejor ábreme la
        calculadora» → «Listo, lo dejo…» and the request lost, 6 of 14): words the guide's reading calls a cancel, in
        more words than its closed form, may ask for something else too. Whether they do is read by the model in a
        closed question of its own, on those words alone (as ALR9 reads what rings): «otra» leaves the guide and the
        turn is the model's, with every tool; «nada» or unreadable, the guide ends in its own words as before. Sending
        every such cancel to the model instead, it cleared the session's memory for «ya no quiero, olvídalo» 3 of 3."""
        started, reply, failure = time.perf_counter(), None, None
        note = MORE_READ_NOTE.format(said=" ".join(str(text).split()))
        body = {"messages": [{"role": "system", "content": MORE_READ_SYSTEM}, {"role": "user", "content": note}],
                "max_tokens": 4, "grammar": MORE_READ_GRAMMAR, "chat_template_kwargs": {"enable_thinking": False},
                "temperature": 0.0, "top_p": 0.8, "top_k": 20, "min_p": 0.0, "seed": self.seed}
        try:
            reply = self.server.ask_apart(body)
            read = str(reply["choices"][0]["message"].get("content") or "").strip()
        except (urllib.error.URLError, OSError, KeyError, IndexError, TypeError, ValueError) as error:
            read, failure = "", type(error).__name__
        label = closed_word(read, MORE_READ_KINDS)
        self._log("turn.routine_more", started, reply, kind=label, failure=failure or (None if label else "unreadable"))
        return label == "otra"

    def _ring_not_asked(self, turn: dict[str, Any], name: str, call: dict[str, Any]) -> bool:
        """ALR9: whether the model's stop or snooze of what rings is held because the person's words, read in their own
        closed question (RING_READ_NOTE, apart from the conversation), ask neither. Read once in a turn; never for the
        acknowledgement rule's call (ring_answer), nor with nothing ringing. Unreadable (the server failed or wrote
        something else) is other: held."""
        if (name != "schedule.alarms" or not turn.get("ringing") or turn.get("ring_answer") is not None
                or str(call["arguments"].get("action") or "") not in ("stop", "snooze")):
            return False
        if "ring_read" not in turn:
            started = time.perf_counter()
            # ALR10 (VIVO19 R19-1): BAXY's question goes with their words only if it was asked while this rang. One
            # asked before it rang is of something else: «¿Quieres que active la herramienta de notas?» (its «sí» taken
            # on the card), then the alarm snoozed earlier rang again under a new id, and «Para la alarma.» beside that
            # question was read «seguir»: held, still ringing.
            asked = (" ".join(str(turn.get("asked_words") or "").split())[-THEIR_ANSWER_ASKED:]
                     if turn.get("ring_ids", set()) & turn.get("asked_while", set()) else "")
            note = RING_READ_NOTE.format(rings=turn["ringing"], said=" ".join(str(turn["text"]).split()),
                                         asked=RING_READ_ASKED.format(asked=asked) if asked else "")
            body = {"messages": [{"role": "system", "content": RING_READ_SYSTEM}, {"role": "user", "content": note}],
                    "max_tokens": 4, "grammar": RING_READ_GRAMMAR, "chat_template_kwargs": {"enable_thinking": False},
                    "temperature": 0.0, "top_p": 0.8, "top_k": 20, "min_p": 0.0, "seed": self.seed}
            reply, failure = None, None
            try:
                reply = self.server.ask_apart(body)
                read = str(reply["choices"][0]["message"].get("content") or "").strip()
            except (urllib.error.URLError, OSError, KeyError, IndexError, TypeError, ValueError) as error:
                read, failure = "", type(error).__name__
            label = closed_word(read, RING_READ_KINDS)
            if label is None:
                failure, label = failure or "unreadable", "otra"
            read = RING_READ_KINDS[label]
            turn["ring_read"] = read
            self._log("turn.ring_read", started, reply, text=None if turn.get("private") else turn["text"], kind=read,
                      operation=name, arguments=call["arguments"], content=None,
                      **({"failure": failure} if failure else {}))
        return turn["ring_read"] not in ("stop", "snooze")

    def _ring_answered(self, request_id: Any, turn: dict[str, Any], answer: ring_answer.Answer,
                       ringing: list[dict[str, Any]]) -> dict[str, Any]:
        """ALR4: the acknowledgement's schedule.alarms call, proposed as the model's would be (in the conversation, the
        kernel authorizes it and the adapter runs it); continue_turn says its receipt in a fixed sentence."""
        started = time.perf_counter()
        call = {"id": self._new_id("call"), "wire": self.wires.name("schedule.alarms"),
                "arguments": answer.arguments(ringing)}
        turn["conv"].append({"role": "assistant", "content": "", "tool_calls": [{
            "id": call["id"], "type": "function",
            "function": {"name": call["wire"], "arguments": json.dumps(call["arguments"], ensure_ascii=False)}}]})
        turn["ring_answer"] = answer
        self._log("turn.ring_answer", started, None, action=answer.action, minutes=answer.minutes, lang=answer.lang,
                  kind=call["arguments"].get("kind"))
        return self._result(request_id, turn, call, None, "turn.decide", started, "")

    def _routine_fired(self, request_id: Any, turn: dict[str, Any], name: str) -> dict[str, Any]:
        """RUT1: baxy.routines run of the routine whose phrase the person said, proposed as the model's call would be (in
        the conversation; the kernel authorizes it and the App runs it); continue_turn proposes its steps."""
        started = time.perf_counter()
        call = {"id": self._new_id("call"), "wire": self.wires.name("baxy.routines"),
                "arguments": {"action": "run", "name": name}, "mind": True}
        turn["conv"].append({"role": "assistant", "content": "", "tool_calls": [{
            "id": call["id"], "type": "function",
            "function": {"name": call["wire"], "arguments": json.dumps(call["arguments"], ensure_ascii=False)}}]})
        self._log("turn.routine_phrase", started, None, routine=name)
        return self._result(request_id, turn, call, None, "turn.decide", started, "")

    def _routine_meant(self, ordered: routine_guide.Order, said: str, answered: str) -> routine_guide.Order | None:
        """RUT11 (REV11 B-4): the routine an order without its name means: the one the last exchange named (the
        person's words beside «rutina», or BAXY's between «»); several named, BAXY asks which; none, its fallback."""
        named = routine_guide.named_in(said, answered, self.routines)
        if len(named) == 1:
            return dataclasses.replace(ordered, name=routine_guide._named(named[0]), it=False)
        if len(named) > 1:
            guide = routine_guide.Guide(lang=ordered.lang, step="which", mode="which", act=ordered.action,
                                        targets=tuple(routine_guide._named(r) for r in named),
                                        ids=routine_guide.keyed(named))
            return routine_guide.Order(ordered.action, ordered.lang, guide=guide)
        return routine_guide.Order("list", ordered.lang) if ordered.fallback == "list" else None

    def _routine_ordered(self, request_id: Any, turn: dict[str, Any], ordered: routine_guide.Order) -> dict[str, Any]:
        """RUT7: a fixed order about the routines. «nueva rutina» (or a one-breath phrase) opens the guide and BAXY
        asks its question; the others are the baxy.routines call they name, proposed as the model's would be.
        RUT11 (REV11 B-4): «cambia la rutina X» opens the guide of its change; every routine at once is one call each
        (deleting them all after its «sí»)."""
        started = time.perf_counter()
        lang = routine_guide.lang_of(ordered.lang)
        if ordered.action == "change" and ordered.guide is None:
            found = routine_guide.find(ordered.name, self.routines)
            # RUT18 (CAL1: «cambia la rutina de las 10:00 a las 11» → «No tengo ninguna rutina «10 00 a las 11».» 10 of 10,
            # with one at 10:00: the name taken was the whole rest, its new time too): a name that is none of theirs by
            # form is read as the model's own call of baxy.routines is (_routine_have, the closed question with their
            # routines by what they are); only what it reads as none of them is said to be no routine of theirs.
            read = self._routine_have(str(turn["text"])) if found is None else None
            if read is not None:
                self._log("turn.routine_order", started, None, action="change", lang=lang, step=None, found=False,
                          read=read[1])
                return self._guide_said(request_id, turn, read[0], "turn.decide", started)
            if found is None:
                text = routine_guide.TEXT[lang]
                have = routine_guide.have(self.routines, lang)
                self._log("turn.routine_order", started, None, action="change", lang=lang, step=None, found=False)
                return self._guide_said(request_id, turn, text["not_found"].format(name=ordered.name, have=have),
                                        "turn.decide", started)
            ordered = dataclasses.replace(ordered, guide=routine_guide.Guide.changing(found, lang, ordered.part))
        if ordered.action.endswith("_all"):
            act = ordered.action[:-4]
            chosen = [r for r in self.routines if isinstance(r, dict)
                      and (act == "delete" or (r.get("active") is not False) == (act == "disable"))]
            names = tuple(routine_guide._named(r) for r in chosen)
            self._log("turn.routine_order", started, None, action=ordered.action, lang=lang, step=None, count=len(names))
            if not names:
                text = routine_guide.TEXT[lang]
                none = "none" if act == "delete" or not self.routines else "none_on" if act == "disable" else "none_off"
                return self._guide_said(request_id, turn, text[none], "turn.decide", started)
            if act == "delete":
                guide = routine_guide.Guide(lang=lang, step="confirm_all", mode="all", act=act, targets=names,
                                            ids=routine_guide.keyed(chosen))
                self._guide, self._guide_at = guide, time.monotonic()
                return self._guide_said(request_id, turn, guide.question(), "turn.decide", started)
            return self._routine_calls(request_id, turn, act, list(names), lang, started)
        self._log("turn.routine_order", started, None, action=ordered.action, lang=ordered.lang,
                  step=ordered.guide.step if ordered.guide is not None else None)
        if ordered.guide is not None:
            ordered.guide.known = self.routines   # RUT17: a routine said in one breath that they already have is said so
            ended = ordered.guide.step == "steps_only"
            self._guide, self._guide_at = (None if ended else ordered.guide), time.monotonic()
            said = ordered.said
            if (ordered.action == "new" and (ordered.guide.kind is None or ordered.guide.after) and not said
                    and routine_guide.heard(str(turn["text"]), ordered.lang, whole=True) is None):
                # RUT14: a routine said in one breath that its form did not split («…abre el guiado desde la primera
                # pregunta»): what they already said is read by the model, and BAXY asks only what is missing. A
                # closed order alone («crea una rutina») says nothing to read: its first question, as before.
                # DIAX1: one of a word its form did not split, where the word ends and the order begins.
                said = self._guide_filled(ordered.guide, str(turn["text"]))
            return self._guide_said(request_id, turn, said or ordered.guide.question(), "turn.decide", started)
        arguments = {"action": ordered.action, **({"name": ordered.name} if ordered.name else {})}
        return self._routine_call(request_id, turn, arguments, (ordered.action, ordered.lang, ordered.name), started)

    def _routine_calls(self, request_id: Any, turn: dict[str, Any], act: str, names: list[str], lang: str,
                       started: float) -> dict[str, Any]:
        """RUT11 (REV11 B-4): the same baxy.routines action on each of these routines, one call after the other (each
        authorized by the kernel); continue_turn proposes the next on a completed receipt and says them all at the end
        in one sentence (routine_guide.told_all). A receipt that is not completed goes to the model as any other."""
        turn["guide_rest"], turn["guide_done"] = names[1:], []
        return self._routine_call(request_id, turn, {"action": act, "name": names[0]}, ("all", lang, act), started)

    def _guide_answered(self, request_id: Any, turn: dict[str, Any], guide: routine_guide.Guide, text: str,
                        unsure: bool, taken: tuple[Any, ...] | None = None, read: str = "") -> dict[str, Any]:
        """RUT7: the person's words as the answer to the guide's question: its next question, said as it is, or (the
        last «sí») the baxy.routines create of what they answered. Nothing else is done with these words.
        RUT14: ``taken``, when the model read them (_guide_read): the guide after them and what it says.
        RUTP3: ``read``, heard with doubt, what the model's reading that is asked again said: «fills» the routine or
        «yes» (Guide.answer)."""
        started = time.perf_counter()
        was = guide.step
        if taken is not None:
            guide, said, arguments, ended = taken[:4]
        else:
            said, arguments, ended = guide.answer(text, self.routines, unsure, self._today(), read)
        # RUT9 (REV9 H4): an answer that answered nothing does not put the silence off.
        self._guide = None if ended else guide
        if ended:
            # DIAX13: a routine made and not saved is folded at the next turn; one saved keeps its exchange (RUT10)
            unsaved = arguments is None and guide.mode == "create" and self._guide_mark is not None
            # the person's words that ended it (the message this turn appended last), kept when the fold keeps theirs
            self._guide_unsaved = turn["conv"][-1] if unsaved and turn["conv"] else None
            self._guide_mark = self._guide_mark if unsaved else None
        self._guide_at = self._guide_at if (guide.misses or guide.unread) and not ended else time.monotonic()
        self._log("turn.routine_guide", started, None, step=was, next=None if ended else guide.step,
                  saved=arguments is not None, lang=guide.lang)
        if arguments is not None and guide.mode == "all":
            turn["guide_named"] = {guide.id_of(name): name for name in guide.targets}
            return self._routine_calls(request_id, turn, guide.act, [guide.id_of(name) for name in guide.targets],
                                       guide.lang, started)
        if arguments is not None:
            # RUT11: the receipt's sentence is the call's own (create, change, or the one «which» chose); REM6: by the
            # name it was asked by, the call by its id
            told = (arguments["action"], guide.lang, guide.name_of(str(arguments.get("name") or "")) or guide.phrase)
            return self._routine_call(request_id, turn, arguments, told, started)
        return self._guide_said(request_id, turn, said, "turn.decide", started)

    def _routine_call(self, request_id: Any, turn: dict[str, Any], arguments: dict[str, Any],
                      told: tuple[str, str, str], started: float, stage: str = "turn.decide") -> dict[str, Any]:
        """RUT7: a baxy.routines call of the mind's own, in the conversation as the model's would be (the kernel
        authorizes it and the App runs it); continue_turn says its receipt in a fixed sentence (routine_guide.told)."""
        call = {"id": self._new_id("call"), "wire": self.wires.name("baxy.routines"), "arguments": arguments,
                "mind": True}
        turn["conv"].append({"role": "assistant", "content": "", "tool_calls": [{
            "id": call["id"], "type": "function",
            "function": {"name": call["wire"], "arguments": json.dumps(arguments, ensure_ascii=False)}}]})
        turn["guide_call"] = told
        return self._result(request_id, turn, call, None, stage, started, "")

    def _routine_have(self, text: str) -> tuple[str, str] | None:
        """INT36G: the person's words that made the model call baxy.routines, when they have routines, read in a closed
        question of their own with those routines listed by what they are (routine_fill.have_body): (what BAXY says,
        what they asked) when they ask something of one they have, and the guide set to ask it; None: a new routine,
        something else or unreadable (the guide of a new one, as before). Deleting, turning off or on one routine asks
        it by what it is and only their «sí» acts; several it may be, or none of theirs named, BAXY asks which; a
        change opens the guide of its change; «list» says the routines the App gave this turn."""
        kept = [r for r in self.routines or [] if isinstance(r, dict)][:routine_fill.MOST_HAVE]
        if not kept:
            return None
        started, lang = time.perf_counter(), routine_guide.lang_of(self.lang)
        body = routine_fill.have_body(kept, text, lang, self.seed)
        body.update(messages=[{"role": "system", "content": self._system()}, *self._history(self.conversation),
                              *body["messages"]], tools=self.tools, tool_choice="none")
        reply, failure, read = None, None, None
        try:
            reply = self.server.chat(body, timeout=ROUTINE_READ_SECONDS)
            read = routine_fill.have_parsed(reply, [routine_guide._named(r) for r in kept])
        except (urllib.error.URLError, OSError, KeyError, IndexError, TypeError, ValueError) as error:
            failure = type(error).__name__
        self._log("turn.routine_have", started, reply, kind=read[0] if read else None,
                  keys=[i + 1 for i in read[1]] if read else None, failure=failure or (None if read else "unreadable"))
        if read is None or read[0] in ("new", "other"):
            return None
        if read[0] == "no":
            # INT37B: their no to what BAXY asked: nothing of their routines is proposed (the guide's own words)
            return routine_guide.Guide(lang=lang)._t("left"), "no"
        act, chosen = read[0], [kept[i] for i in read[1]]
        if act == "list":
            listed = json.dumps({"status": "completed", "observed": {"routines": kept, "count": len(kept)}})
            said = routine_guide.told(listed, "list", lang, routines=kept)
            return (said, act) if said else None
        verb = {"turn_off": "disable", "turn_on": "enable"}.get(act, act)
        # none of theirs named: any of them may be it (one alone is asked by what it is, as one named)
        among = chosen or kept
        if len(among) == 1 and act == "change":
            guide = routine_guide.Guide.changing(among[0], lang)
            # RUT17: what their words already say of the change (its time, days or text), read as RUT14 reads a new one
            read = self._routine_read(guide, text, "") if guide.step == "what" else None
            if read is not None:
                guide.changed_by(read, kept)
        elif len(among) == 1:
            guide = routine_guide.Guide(lang=lang, step="confirm_all", mode="all", act=verb,
                                        targets=(routine_guide._named(among[0]),), ids=routine_guide.keyed(among),
                                        about=routine_guide._item(among[0], lang))
        else:
            guide = routine_guide.Guide(lang=lang, step="which", mode="which", act=verb, described=True,
                                        targets=tuple(routine_guide._named(r) for r in among),
                                        ids=routine_guide.keyed(among))
        said = guide.question()
        self._guide, self._guide_at = (None if guide.step == "steps_only" else guide), time.monotonic()
        return said, act

    def _days_named(self, ordered: routine_guide.Order) -> routine_guide.Order | None:
        """ALAR3 (T15 of VIVO8: «borra la rutina de los lunes» → «No tengo ninguna rutina «lunes».» 10 of 10, with one
        routine on Mondays at 10:00): a fixed order whose name is only days of the week (routine_guide.on_days, by form)
        is about the routine on those days, by what it is: one, and BAXY asks about it saying what it is (only their
        «sí» acts, as for one found by its clock); several, and BAXY asks which. None: no routine is on those days."""
        found = routine_guide.on_days(ordered.name, self.routines)
        if not found:
            return None
        lang = routine_guide.lang_of(ordered.lang)
        if len(found) == 1:
            ask = routine_guide.Guide(lang=lang, step="confirm_all", mode="all", act=ordered.action,
                                      targets=(routine_guide._named(found[0]),), ids=routine_guide.keyed(found),
                                      about=routine_guide._item(found[0], lang))
        else:
            ask = routine_guide.Guide(lang=lang, step="which", mode="which", act=ordered.action,
                                      targets=tuple(routine_guide._named(r) for r in found),
                                      ids=routine_guide.keyed(found))
        return routine_guide.Order(ordered.action, ordered.lang, guide=ask)

    def _clock_named(self, ordered: routine_guide.Order) -> routine_guide.Order:
        """RUT17 (VIVO22: «Borra la rutina de las diez de la mañana.» → «No tengo ninguna rutina «diez de la mañana».»):
        a fixed order whose name is none of their routines' by form. The time that name says, as the model reads it in
        a closed question (routine_fill.clock_body), that is the clock of one routine of theirs and no other, makes that
        routine the one asked about, by what it is, before anything is done (only their «sí» acts); else the order goes
        on as it was (RoutinesHandler says it has no such routine)."""
        started, reply, failure, clock = time.perf_counter(), None, None, None
        body = routine_fill.clock_body(ordered.name, self.seed)
        body.update(messages=[{"role": "system", "content": self._system()}, *self._history(self.conversation),
                              *body["messages"]], tools=self.tools, tool_choice="none")
        try:
            reply = self.server.chat(body, timeout=ROUTINE_READ_SECONDS)
            clock = routine_fill.clock_parsed(reply)
        except (urllib.error.URLError, OSError, KeyError, IndexError, TypeError, ValueError) as error:
            failure = type(error).__name__
        self._log("turn.routine_clock", started, reply, kind=clock, failure=failure)
        at = [r for r in self.routines if clock and isinstance(r, dict) and isinstance(r.get("trigger"), dict)
              and r["trigger"].get("at") == clock]
        if len(at) != 1:
            return ordered
        lang = routine_guide.lang_of(ordered.lang)
        ask = routine_guide.Guide(lang=lang, step="confirm_all", mode="all", act=ordered.action,
                                  targets=(routine_guide._named(at[0]),), ids=routine_guide.keyed(at),
                                  about=routine_guide._item(at[0], lang))
        return routine_guide.Order(ordered.action, ordered.lang, guide=ask)

    def _asked_it(self, turn: dict[str, Any]) -> bool:
        """RUT17 (INT37B, the App: «Borra la de las 10:00.» → the model's «¿Quieres que la borre?» → «Sí.» → «¿Borro esta
        rutina…?» → a second «sí»): whether the person's words are already the «sí» the guide just set (_routine_have)
        would ask for deleting, turning off or on one routine: BAXY's own last words were a question (asked_words) that
        named that routine and no other of theirs (routine_guide.named_in: its name, phrase or clock, by form), and their
        words are a plain «sí» to it (Guide._said_yes). Anything else, and the guide asks, saying which."""
        guide = self._guide
        if (guide is None or guide.step != "confirm_all" or guide.mode != "all" or len(guide.ids) != 1
                or guide.act not in ("delete", "disable", "enable")):
            return False
        named = routine_guide.named_in("", str(turn.get("asked_words") or ""), self.routines)
        return routine_guide.keyed(named) == guide.ids and guide._said_yes(str(turn["text"]))

    def _guide_filled(self, guide: routine_guide.Guide, text: str) -> str:
        """RUT14: a guide just opened takes what the person already said (their words of this turn and of the
        conversation before it), as the model reads it; what BAXY says instead of its question when a word or an order
        said cannot be one, else nothing. Unreadable, the guide stays at its first question.
        REC1: first what the model already gave in a reminder «said_days» held (_held_ring), then its reading.
        I157 (the review of rec1, R1): the held call carries no text of the person to leave out of the words its hour
        is checked against, so a half of the day that is a word of the text («no llegar tarde cada martes a las 8»)
        stood as the hour's, and BAXY proposed 20:00 where the 1.5.6 asked. The reading leaves its text out
        (routine_fill._when): when it reads that same hour said with no half, the half is not the hour's and is asked."""
        held, refused = self._held_ring(guide, text)
        if held is not None:
            guide.fill(held, self.routines)
        # FILA12 (RVF11, ALAR3 R6: «sí» to BAXY's «¿A las 8:00 de la mañana o de la tarde?» opened the guide again, and t
        # closed to all their words of the conversation was read as their whole order): t is closed to the words of this
        # turn only, and only when the text refused was written from them (routine_fill.of_these_words, by form): the
        # order said in this turn, after other talk or at once; a text of an earlier turn is read as before
        refused = bool(refused) and routine_fill.of_these_words(refused, text)
        read = self._routine_read(guide, text, "", closed=refused)
        if read is None and refused:
            # FILA12 (RVF11): a provider by API may not take «pattern» in the schema (or the server failed it): read once
            # as before, so the hour and the days are not lost with it
            read = self._routine_read(guide, text, "")
        if (read is not None and read.refused and not refused and routine_fill.of_these_words(read.refused, text)
                and (read.kind or guide.kind) != "word" and not guide.say):
            # FILA11 (T13 on the 18284: the reading itself wrote «revisa las facturas» for «que revise las facturas»):
            # in the turn that opens the guide, with no text yet, so that BAXY would ask «¿Qué quieres que te diga?»,
            # the reading is asked once more with t closed to their words, and its text is taken with its time (when),
            # read leaving that text out (FILA12, RVF11 hallazgo 7: «tarde» of «que no llegue tarde» is the text's, not
            # the half of «a las 8», when the text refused had not it); the rest stays as first read
            second = self._routine_read(guide, text, "", closed=True)
            if second is not None and second.text:
                read = dataclasses.replace(read, text=second.text, fresh=second.fresh, refused="",
                                           when=second.when if second.when is not None else read.when)
        if read is None:
            return ""
        if (read.text and set(routine_fill.fold(text).split()) <= set(routine_fill.fold(read.text).split())
                and any(when.hour is not None or when.repeat
                        for _, _, when in routine_fill._time_runs(routine_guide._time_words(read.text)))):
            # F11B (banco c11b, 10 de 10 once the guide stayed): a text that carries every word of the turn that opens
            # the guide and a time of its own (an hour or days) is that order («prepárame una rutina de cada lunes…» as
            # what BAXY says), not what to say: asked. A turn that is only the text («saca la basura» to the model's
            # own question, a «sí» whose words are in it) has no time and stays (review of F11B, H1/H2).
            read = dataclasses.replace(read, text="", fresh=False)
        took, again = held.when if held is not None else None, read.when
        if (took is not None and took.meridiem and again is not None and again.clock() is None
                and (again.hour, again.minute) == (took.hour, took.minute) == (guide.when.hour, guide.when.minute)):
            guide.when = dataclasses.replace(guide.when, meridiem=None, fixed=False)
        return guide.fill(read, self.routines)

    def _held_ring(self, guide: routine_guide.Guide,
                   text: str) -> tuple[routine_fill.Read | None, str]:
        """REC1 (the 1.5.6 live, 17-11: a weekly reminder said with its text cost four turns): the
        title and the hour of the schedule.alarms create «said_days» held (ring_days_not_run) in this same turn, as the
        fields of the routine being made, checked against the words of this turn as the model's reading is
        (routine_fill.checked): what they did not say is not taken. The guide that opens took only the model's
        reading, whose text the 4B writes in BAXY's voice («riega las plantas» for «regar las plantas», seeds 0-2 of
        3), which the check refuses: BAXY asked again for a text the model had typed. Only this turn: one held in the
        turn before may be of another request («…cada martes a las 8» and then a new routine for the Mondays), and its
        hour or title passed the check of the words said since then (independent review of REC1). None: nothing
        held.
        FILA11: and the title the check refused («Revisar facturas» for «que revise las facturas»), or nothing: then the
        model's reading of this same turn reads t closed to their words of this turn (routine_fill.theirs_pattern),
        when the title refused was written from those words (routine_fill.of_these_words; _guide_filled)."""
        if guide.kind not in (None, "time"):
            return None, ""
        conversation = self.conversation
        arguments = None
        for at in range(len(conversation) - 1, -1, -1):
            message = conversation[at]
            content = message.get("content")
            if message.get("role") == "user" and isinstance(content, str) and not content.startswith("["):
                break   # the person's words of this turn: what was held before them is of an earlier turn
            for call in message.get("tool_calls") or []:
                wire = call["function"]["name"]
                if arguments is not None or self.wire_to_op.get(wire, wire) not in (RING_TOOL, "schedule_alarms"):
                    continue
                result = next((str(later.get("content") or "") for later in conversation[at + 1:]
                               if later.get("role") == "tool" and later.get("tool_call_id") == call.get("id")), "")
                try:
                    held, _ = json.JSONDecoder().raw_decode(result)
                    asked = json.loads(call["function"].get("arguments") or "{}")
                except (json.JSONDecodeError, TypeError):
                    continue
                if isinstance(held, dict) and held.get("status") == "not_run" and isinstance(held.get("days"), list) \
                        and isinstance(asked, dict) and asked.get("action") == "create":
                    arguments = asked
            if arguments is not None:
                break
        if arguments is None:
            return None, ""
        fields: dict[str, Any] = {"trigger": "time", "does": "answer", "given": ["trigger"]}
        due = self._ring_due({"at": arguments["at"]}) if arguments.get("at") else None
        if due is not None:
            fields.update(hour=str(due.hour), minute=str(due.minute))
            fields["given"].append("hour")
        title = arguments.get("title")
        # A title that itself says a time or days («Recordatorio todos los lunes a las 10») names the reminder, it is
        # no text to say: taken as one, its words took the hour out of what was said (routine_fill._when leaves the
        # text out) and BAXY asked «¿A qué hora?» again and again (REC1, 4 of 30 saved, base 20 of 30). The filter is
        # wider than that (the review of rec1, R4): any title in which the tables of time read a number, a day or a
        # half of the day is left out («Tomar 2 pastillas», «No llegar tarde»); for those BAXY has only the model's
        # reading, as in the 1.5.6.
        named = routine_guide._time_words(title) if isinstance(title, str) else []
        if named and not routine_fill._times([title], []) and not routine_fill._days_said(named):
            fields["text"] = title
            fields["given"].append("text")
        read = routine_fill.checked(fields, [text], guide.when.days)
        self._log("turn.routine_held", time.perf_counter(), None, text=bool(read.text),
                  hour=read.when is not None and read.when.hour is not None)
        return read, fields["text"] if "text" in fields["given"] and not read.text else ""

    def _guide_said(self, request_id: Any, turn: dict[str, Any], said: str, stage: str,
                    started: float) -> dict[str, Any]:
        """RUT7: a fixed sentence of the guide as BAXY's words of this turn."""
        message = {"role": "assistant", "content": said}
        turn["conv"].append(message)
        if self._guide is not None and self._guide_mark is None:
            self._guide_mark = turn.get("began"), message   # DIAX13: where its exchange begins (_fold_guide)
        if self.foresee is not None:
            try:
                self.foresee(said, True)  # its voice is made while the App publishes it, as _next's words
            except Exception:  # noqa: BLE001 - a failing look-ahead never fails the answer
                pass
        return self._result(request_id, turn, None, None, stage, started, said)

    def _routine_steps(self, request_id: Any, turn: dict[str, Any], received: str) -> dict[str, Any] | None:
        """RUT1: after a completed run, its steps as calls of BAXY in this turn, one by one through the App (each one
        authorized by the kernel, its «sí» included); a routine that only says gets its texts said. None: not a run."""
        given = routines.steps(received)
        if given is None:
            return None
        calls, says = given
        started = time.perf_counter()
        if not calls:
            return self._routine_said(request_id, turn, says, started) if says else None
        proposed = [{"id": self._new_id("call"), "wire": self.wires.name(op), "arguments": arguments}
                    for op, arguments in calls]
        turn["conv"].append({"role": "assistant", "content": "", "tool_calls": [{
            "id": call["id"], "type": "function",
            "function": {"name": call["wire"], "arguments": json.dumps(call["arguments"], ensure_ascii=False)}}
            for call in proposed]})
        turn["queue"] = proposed[1:]
        if says:
            turn["routine_say"] = says
        self._log("turn.routine_steps", started, None, steps=len(proposed), says=len(says))
        return self._result(request_id, turn, proposed[0], None, "turn.continue", started, "")

    def _routine_said(self, request_id: Any, turn: dict[str, Any], says: list[str], started: float) -> dict[str, Any]:
        """RUT1: a routine's «say» steps, once every call of it completed: the person's own texts, said as they wrote
        them (RUTINAS.md §5)."""
        said = " ".join(text.strip() for text in says if text.strip())
        turn["conv"].append({"role": "assistant", "content": said})
        if self.foresee is not None:
            try:
                self.foresee(said, True)
            except Exception:  # noqa: BLE001 - a failing look-ahead never fails the answer
                pass
        return self._result(request_id, turn, None, None, "turn.continue", started, said)

    def beat(self, request_id: Any, context: dict[str, Any]) -> dict[str, Any]:
        """The heartbeat: nobody spoke; the model looks at the moment in a conversation of its own (OpenClaw's isolated
        heartbeat session), says what is happening and whether to intervene, and only then acts, proposes or says
        something. Same tools (the cached prefix: the template puts them first) and a system text without the «¿ya lo
        hiciste?» sentence; what it did joins the person's conversation only if it intervened."""
        started = time.perf_counter()
        self._turned = True
        if self._beat is not None:
            # Review 2026-10-22: a heartbeat the App never ended is closed as end_beat closes it, never overwritten
            # with what BAXY said or did in it unsaid.
            self.end_beat()
        conv = [{"role": "user", "content": beat_message(context)}]
        # Review 2026-10-22: a heartbeat that read the person's memory keeps out of the trace what it deduced from it and
        # what it said, as a turn does from its memory call on (_result).
        private = bool(context.get("memory"))
        # PRIV2 (RVS38 A2): what it read of memory stays out of the conversation, not out of what the guards compare;
        # PRIV3 (RVS39 A1): a call the heartbeat itself writes with it is held too. PRIV4 (RVS41 A3): compared in this
        # heartbeat only (its «read»), and kept for the session only if it acted (end_beat): a silent one leaves nothing.
        read = "; ".join(str(v) for v in context.get("memory") or [])
        # The decision whether to intervene is greedy: on the open scenes 32 → 34 of 40 sampled against greedy.
        reply = self.server.chat({"messages": [{"role": "system", "content": self._system(beat=True)}, *conv],
                                  "tools": self.tools, "tool_choice": "none", "max_tokens": 400,
                                  "chat_template_kwargs": {"enable_thinking": False},
                                  "temperature": 0.0, "top_p": 0.8, "top_k": 20, "min_p": 0.0,
                                  "seed": 0,
                                  "response_format": {"type": "json_schema",
                                                      "json_schema": {"name": "latido", "schema": BEAT_DECISION}}})
        content = (reply["choices"][0]["message"].get("content") or "").strip()
        try:
            decision = json.loads(content)
        except json.JSONDecodeError:
            decision = None
        if not isinstance(decision, dict) or not isinstance(decision.get("intervenir"), bool):
            # Unreadable (cut by the token budget, or not the schema): said as what it is, never as a silence.
            self._log("turn.beat.decide", started, reply, text="[latido]", content=None if private else content,
                      failure="unreadable")
            return {"type": "turn.result", "id": request_id, "kind": "failure", "operation": None, "arguments": None,
                    "question": "", "reply": ""}
        intervene = decision["intervenir"]
        self._log("turn.beat.decide", started, reply, text="[latido]", content=None if private else content,
                  intervene=intervene)
        self._beat = {"conv": conv, "queue": [], "awaiting": None, "text": "[latido]", "beat": True,
                      "silent": not intervene, "private": private, "read": read}
        if not intervene:
            return {"type": "turn.result", "id": request_id, "kind": "silence", "operation": None, "arguments": None,
                    "question": "", "reply": ""}
        # The analysis stays as the model's own words, not as JSON: with its JSON before it, the model answered the
        # second move in JSON again (practice scene P023). Al máximo 10.3: the motives it found go before it, as words
        # too: the move that acts read only the analysis (PALANCAS-nb 10.3, scenes P002 and P023).
        motives = "; ".join(f"{m}: {decision.get(m) or ''}" for m in _MOTIVES)
        conv.append({"role": "assistant", "content": f"{motives}. {decision.get('analisis') or ''}".rstrip()})
        conv.append({"role": "user", "content": BEAT_ACT})
        return self._next(request_id, "turn.beat", self._beat)

    def end_beat(self) -> None:
        """The App ended the heartbeat's turn: a beat that was not silent is part of the conversation from now on (the
        person may answer what BAXY said or proposed); a silent one leaves no trace."""
        beat, self._beat = self._beat, None
        if not beat or beat.get("silent"):
            return
        if beat.get("awaiting"):
            beat["conv"].append({"role": "tool", "tool_call_id": beat["awaiting"], "content": NO_RESULT})
            self._ran_add(beat.get("calling"), NO_RESULT_RAN)
        if beat.get("asked"):
            beat["conv"].append({"role": "tool", "tool_call_id": beat["asked"], "content": ASKED})
        pending = [c["id"] for c in beat.get("queue") or []]
        for call_id in [*beat.get("after_asked", []), *pending]:
            if call_id:
                beat["conv"].append({"role": "tool", "tool_call_id": call_id, "content": NOT_RUN})
        self._close_open_calls()
        # Review 2026-10-22 (R10.2 of the notebook): what the person may answer is what BAXY said and did, not what the
        # heartbeat read (its moment, its rules, its analysis and the order to act, the first three messages).
        acted = beat["conv"][3:]
        self._keep_text(beat.get("read") or "")
        if acted:
            self.conversation.extend([{"role": "user", "content": BEAT_MARK}, *acted])
        self._trim()

    def prefill(self, clock: bool = False) -> bool:
        """Al máximo W5 (PREFILL_MARK): with no turn open, the conversation is read into the slot as the next request
        will show it; whether it was. The template is asked for the conversation with a request after it (a user
        message, as the clock of the next turn or a confirmation's label is), and its text is cut where that request
        begins: what comes before it is the start of the next prompt to the character, and it ends in «<|im_end|>\\n»
        before «<|im_start|>», so it is tokenized there as in the whole prompt. Nothing is read while a call waits for
        its result, while the model's question (ask_user) waits for the person's words (they come as its result, and
        the turn's messages keep their form), during a heartbeat, or with nothing to read.

        ``clock`` (al máximo, palanca 5, early.py: «Baxy» was heard): the next turn's clock is read too, as a turn with
        no call waiting for the person's «sí» begins, so the GPU is awake and the slot holds all but the person's words
        when they come. The prompt does not change: a clock of another minute is read by the decision itself from where
        they differ (a call waiting for the «sí» and the ear's unsure words are a note of their own after the clock,
        Mind.decide). BAXY_RENEW_PREFILL does not turn it off (BAXY_RENEW_WAKE_WARM does)."""
        self._prefill_rounds = self._prefill_rounds + 1 if self.gave_way is not None else 1
        turn, self.gave_way = self._turn or {}, None
        if ((not clock and os.environ.get("BAXY_RENEW_PREFILL", "").strip() == "0")
                or (not self.conversation and not clock) or self._beat is not None
                or turn.get("awaiting") or turn.get("asked") or turn.get("queue")):
            return False
        started = time.perf_counter()
        self._age_bodies()  # as the next decision will show it, so it does not re-read from the older turn on
        told = {"clock": True} if clock else {}  # the wake's row says so, whether it was read, failed or gave way
        self._captures_kept = False  # as a turn with nothing waiting will tell it
        after = [{"role": "user", "content": self._clock()}] if clock else []
        body = {"messages": [{"role": "system", "content": self._system()}, *self._history(self.conversation),
                             *after, {"role": "user", "content": PREFILL_MARK}],
                "tools": self.tools, "chat_template_kwargs": {"enable_thinking": False}}
        fmt = self.call_format
        if fmt is None or not fmt.user_open or not fmt.turn_end:
            # MOD3: a template whose turns could not be read (call_format.derive) has no place to cut.
            self._log("warm.history", started, None, failure="unformatted", **told)
            return False
        try:
            rendered = self.server.template(body)
            # MOD3: where the person's message opens and the one before it ends, in this model's template (Qwen3.5:
            # «<|im_start|>user\n», «<|im_end|>\n»).
            cut = rendered.rfind(fmt.user_open + PREFILL_MARK)
            if cut <= 0 or not rendered[:cut].endswith(fmt.turn_end):
                self._log("warm.history", started, None, failure="unrendered", **told)
                return False
            # Auditoría de la mente (w8): the slot now holds the person's conversation (a kept session's, loaded before
            # any turn), so the warm-up no longer keeps it on disk (Mind.warm), as after a turn.
            self._turned = True
            reply = self.server.prefill(rendered[:cut])
        except Yielded:  # not a failure: it is read again once the request is answered (gave_way)
            self._log("warm.history", started, None, yielded=True, **told)
            self.gave_way = clock
            return False
        except Exception as error:  # noqa: BLE001 - the next decision reads it itself, as it did before
            self._log("warm.history", started, None, failure=type(error).__name__, **told)
            if isinstance(error, TimeoutError) and self._prefill_rounds < PREFILL_ROUNDS:
                self.gave_way = clock
            return False
        self._log("warm.history", started, reply, messages=len(self.conversation), **told)
        return True

    def _ran_add(self, calling: Any, outcome: str, call_id: str | None = None) -> None:
        """One call of the session and how it ended, for the clock (8.1)."""
        wire = CONFIRM["function"]["name"] if calling == CONFIRM_OPERATION else self.wires.name(str(calling or "?"))
        self._ran, self._ran_count = [*self._ran, f"{wire} → {outcome}"][-SESSION_CALLS:], self._ran_count + 1
        self._ran_ids = [*self._ran_ids, call_id][-SESSION_CALLS:]

    def _ran_unanswered(self, ended: dict[str, Any] | None) -> None:
        """The session's call whose question ended unanswered, as the App says it, no longer waits for a «sí» (8.1): not
        in the clock's calls, nor in the facts lines of the turn that asked."""
        if ended is None:
            return
        wire = self.wires.name(str(ended["operation"]))
        if f"{wire} → {WAITS_FOR_YES}" not in self._ran:
            return
        first = len(self._ran) - 1 - self._ran[::-1].index(f"{wire} → {WAITS_FOR_YES}")
        # Prefijo c3, S4: an unclear answer left the same question waiting, and its confirm_pending says so too (named
        # with aid «confirm_names_call», bare without it).
        confirm = CONFIRM["function"]["name"]
        again = {f"{confirm} ({wire}) → {WAITS_FOR_YES}", f"{confirm} → {WAITS_FOR_YES}"}
        # One the kernel challenged again after it had started may have had its effect (as ended_result tells it).
        how = (NO_RESULT_RAN if ended.get("effectUncertain") is True
               else UNANSWERED.get(str(ended.get("ended")), UNANSWERED["dropped"]))
        for last in [first, *(index for index in range(first + 1, len(self._ran)) if self._ran[index] in again)]:
            waiting = self._ran[last]
            told = waiting[:-len(WAITS_FOR_YES)] + how
            self._ran = [told if index == last else entry for index, entry in enumerate(self._ran)]
            # Sesión larga sobre 8fa1e1430 (R7-NB-2): and so does the turn that asked, which the model reads beside the
            # clock: its facts line still said «espera el sí», and the same close of a new window tramos later was a
            # question again (clarify 0.46 against app 0.41, confirm 0.11 as a rival). Retold from its result to the
            # next clock, once: the prefix is read again from there. The newest result with its id that still says it
            # waits: the model's ids may repeat.
            call_id = self._ran_ids[last]
            results = [i for i, m in enumerate(self.conversation) if call_id and m["role"] == "tool"
                       and m.get("tool_call_id") == call_id and waiting in str(m.get("content") or "")]
            for message in self.conversation[results[-1]:] if results else []:
                if message["role"] == "user" and str(message.get("content") or "").startswith(CLOCK_MARK):
                    break
                if message["role"] == "tool":
                    message["content"] = str(message.get("content") or "").replace(waiting, told)

    def _ran_told(self, captures_kept: bool = False) -> list[str]:
        """The clock's calls of the session (8.1). Aid «clock_omitted» (auditoría de la mente, w8, 2026-10-23): one whose
        result lost its body (1.1, or its turn was cut) is told as the kept facts lines tell it (COMPACTED_FACTS: «lo
        que vio se omitió»), not «lo que vio está arriba» beside those lines saying it was left out. Aid «capture_gone»
        (CAPTURE_GONE): unless `captures_kept`, a call whose result names a capture says it is gone and of when it was."""
        told = self._ran
        if _aid_on("clock_omitted"):
            bodies = {m.get("tool_call_id") for m in self.conversation
                      if m.get("role") == "tool" and not str(m.get("content") or "").startswith(COMPACTED)}
            told = [entry if call_id is None or call_id in bodies else _omitted(entry)
                    for entry, call_id in zip(told, self._ran_ids)]
        if captures_kept or not _aid_on("capture_gone"):
            return told
        named: dict[Any, str] = {}
        taken: dict[str, str] = {}
        for message in self.conversation:
            if message.get("role") != "tool":
                continue
            for capture in _captures(_result_body(str(message.get("content") or ""))):
                named.setdefault(message.get("tool_call_id"), capture["captureId"])
                if (when := _taken_at(capture.get("createdAtUtc"))) is not None:
                    taken[capture["captureId"]] = when
        return [entry + CAPTURE_GONE.format(when=taken.get(named[call_id], "entonces"))
                if call_id is not None and call_id in named else entry
                for entry, call_id in zip(told, self._ran_ids)]

    def _capture_note(self) -> str:
        """Aid «capture_gone» (CAPTURE_NOTE): the newest capture of the earlier turns is gone, unless a call waits."""
        if self._captures_kept or not _aid_on("capture_gone"):
            return ""
        newest, taken, aged, read = None, {}, {}, {}
        names = {call.get("id"): (call.get("function") or {}).get("name") for message in self.conversation
                 for call in message.get("tool_calls") or [] if isinstance(call, dict)}
        now = self._now()
        for message in self.conversation:
            if message.get("role") == "tool":
                for capture in _captures(_result_body(str(message.get("content") or ""))):
                    newest = capture["captureId"]
                    if (when := _taken_at(capture.get("createdAtUtc"))) is not None:
                        taken[newest] = when
                    if (age := _age(capture.get("createdAtUtc"), now)) is not None:
                        aged[newest] = age
                    if isinstance(name := names.get(message.get("tool_call_id")), str):
                        read.setdefault(newest, {})[name] = None
        if newest is None:
            return ""
        shown = _shown_by(list(read.get(newest, {})))
        if newest in aged:
            return CAPTURE_AGE_NOTE.format(age=aged[newest], shown=shown)
        return CAPTURE_NOTE.format(when=taken.get(newest, _t("un turno anterior")), shown=shown)

    def _receipt(self, turn: dict[str, Any], wire: str, observation: str, outcome: str) -> None:
        """A call of the turn as the answer check reads it (aid «answer_check»), and in the session's calls. A
        confirmation's own call stands for the operation it answered: the one its result names, else the one the App
        said was waiting, else any (CONFIRM_OPERATION)."""
        op = str(turn.get("calling") or "?")
        if op == CONFIRM_OPERATION:
            try:
                named = json.loads(observation).get("operation")
            except (json.JSONDecodeError, AttributeError):
                named = None
            op = str(named or turn.get("pending_op") or CONFIRM_OPERATION)
        completed = outcome.startswith(COMPLETED_OUTCOMES)
        read = self.risk.get(self.wires.name(op)) == "read_only"
        try:
            arguments = json.loads(turn.get("calling_args") or "{}")
        except json.JSONDecodeError:
            arguments = {}
        turn.setdefault("receipts", []).append({"op": op, "tool": wire, "arguments": arguments,
                                                "observation": observation, "outcome": outcome,
                                                "completed": completed, "read": read})
        self._session_call((op, completed, read))
        # PAN7: what the call named (an application or a window by its name), for the check's rule «unclosed_name».
        target = next((str(arguments[key])[:200] for key in ("appId", "name", "title", "processName")
                       if isinstance(arguments, dict) and isinstance(arguments.get(key), str) and arguments[key].strip()),
                      None)
        self._states = [*self._states, {"op": op, "tool": wire, "observation": _scalars(observation), "outcome": outcome,
                                        "completed": completed, "read": read, "target": target}][-SESSION_CALLS:]

    def _session_call(self, call: tuple[str, bool, bool]) -> None:
        """One call of the session for the answer check, which only asks whether one of a kind completed or ran at all:
        each (operation, completed, read) is kept once (revisión de calidad de la mente: one entry per call, for good,
        exported with the session and deep-copied by every early decision)."""
        if self._calls is not None and call not in self._calls:
            self._calls.append(call)

    def _close_open_calls(self) -> None:
        """A call the App never answered (the turn ended first) gets its honest result, so the conversation stays a
        valid tool transcript and the model never reads an unanswered call as done."""
        turn = self._turn or {}
        if turn.get("awaiting") and (turn.get("unsure") or {}).get("id") != turn["awaiting"]:  # P2.43: never ran
            self.conversation.append({"role": "tool", "tool_call_id": turn["awaiting"], "content": NO_RESULT})
            self._ran_add(turn.get("calling"), NO_RESULT_RAN)
            op = str(turn.get("calling") or "?")  # it may have run: never a completed call of the session
            self._session_call((op, False, self.risk.get(self.wires.name(op)) == "read_only"))
        if turn.get("asked"):
            self.conversation.append({"role": "tool", "tool_call_id": turn["asked"], "content": ASKED})
        pending = [c["id"] for c in turn.get("queue") or []]
        for call_id in [*turn.get("after_asked", []), *pending]:
            if call_id:
                self.conversation.append({"role": "tool", "tool_call_id": call_id, "content": NOT_RUN})
        self._turn = None

    def _trim(self) -> None:
        """Keep the last turns that fit the budget; a turn starts at its clock, so no call loses its result. While they
        fit, nothing already sent changes (the model re-reads from the first changed message on). Past a bound, one
        rewrite: the oldest turns go down to TRIM_TURNS_TO of the count, every kept closed turn loses its results'
        bodies (1.1, in one block), and the oldest turns go until what is left fits TRIM_TO of every bound."""
        # Renew al máximo (w5): 1.1 left out bodies only down to TRIM_TO of the characters and kept every turn, so the
        # count bound came back a turn or two later and the whole history was re-read again (sesión larga, notebook
        # 2026-10-22: turns 12 and 14 re-read 2,844 and 1,932 tokens, the base 747 and 333). One deep rewrite instead.
        turns = self._turn_sizes()
        if len(turns) <= 1 or self._fits(turns):
            return
        dropped = 0
        while dropped < len(turns) - 1 and len(turns) - dropped > self._bounds()[0] * TRIM_TURNS_TO:
            dropped += 1
        starts = [t[0] for t in turns[dropped:]]
        if any([self._compact(self.conversation[start:end]) for start, end in zip(starts, starts[1:])]):
            turns = self._turn_sizes()
        while dropped < len(turns) - 1 and not self._fits(turns[dropped:], TRIM_TO, cut=True):
            dropped += 1
        if dropped:
            self._drop(turns[dropped][0], dropped)
        self._prune_refs()

    def _age_bodies(self) -> None:
        """Aid «old_bodies» (noche P0.2, OLD_BODY_CHARS): before the newest closed turn with results, each result whose
        body is longer than OLD_BODY_CHARS keeps only its turn's facts. The prefix is edited only there, once per turn,
        and the read ahead does it before the next decision (prefill)."""
        starts = self._turn_starts()
        if len(starts) < 2 or not _aid_on("old_bodies"):
            return
        # Revisión de PC-R1-W2: a turn with no results (a question answered in words, a doubt and its answer) aged the
        # reading before it, and a third question about one reading found it gone. Only a newer reading ages one.
        ends = [*starts[1:], len(self.conversation)]
        read = [start for start, end in zip(starts, ends)
                if any(m["role"] == "tool" and TURN_FACTS in str(m.get("content") or "")
                       for m in self.conversation[start:end])]
        old = self.conversation[:read[-1] if read else 0]
        if self._compact([m for m in old if str(m.get("content") or "").rfind(TURN_FACTS) > OLD_BODY_CHARS]):
            self._prune_refs()

    def _prune_refs(self) -> None:
        """Revisión de calidad de la mente (2026-10-25): the short references the conversation no longer shows (their
        turns cut out, their results' bodies left out) are not kept: every address of the session stayed in _refs, and
        with it in the exported session (the App's 1 MiB per line) and in what an early decision deep-copies. An open
        heartbeat's own messages count as shown."""
        if not self._refs:
            return
        shown = json.dumps([self.conversation, (self._beat or {}).get("conv"), (self._turn or {}).get("conv")],
                           ensure_ascii=False)
        alive = set(_REF.findall(shown))
        if len(alive) < len(self._refs):
            self._refs = {ref: value for ref, value in self._refs.items() if ref in alive}
            self._ref_of = {value: ref for ref, value in self._refs.items()}

    def _drop(self, end: int, turns: int) -> None:
        """Take out the oldest `turns`, up to the first kept turn's clock (`end`): an earlier note of what was cut goes
        with them, and the new one says how many are gone and, for the newest of them that fit, what the person asked
        and how each call ended (w5). In place: an open turn's conversation is this same list (the notebook's review of
        1.1/1.2, 2026-10-22)."""
        cut = self.conversation[:end]
        lines = []
        earlier = str(cut[0].get("content") or "") if cut else ""
        if earlier.startswith(TRIMMED[:TRIMMED.index(":")]):
            lines = earlier.split(GIST_LINE)[1:]
            lines[-1:] = [lines[-1].split("\n")[0]] if lines else []
            cut = cut[1:]
            # A kept session starts its count again (load_session): the earlier note's own count is not lost.
            told = re.match(r"\D*(\d+)", earlier)
            self.trimmed_turns = max(self.trimmed_turns, int(told.group(1)) if told else 0)
        starts = [i for i, m in enumerate(cut)
                  if i and m["role"] == "user" and str(m.get("content") or "").startswith(CLOCK_MARK)]
        bounds = [0, *starts, len(cut)]
        lines += [self._gist(cut[a:b]) for a, b in zip(bounds, bounds[1:]) if a < b]
        lines = [line for line in lines if line]
        kept: list[str] = []
        for line in reversed(lines):
            if sum(len(k) for k in kept) + len(line) > GIST_CHARS:
                break
            kept.insert(0, line)
        del self.conversation[:end]
        self.trimmed_turns += turns
        note = (TRIMMED_GIST.format(n=self.trimmed_turns, k=len(kept), lines="".join(GIST_LINE + k for k in kept))
                if kept else TRIMMED.format(n=self.trimmed_turns))
        self.conversation.insert(0, {"role": "user", "content": note})

    @staticmethod
    def _gist(messages: list[dict[str, Any]]) -> str:
        """One cut turn in a line (w5): the person's words, clipped, and how its calls ended, from the facts line each
        loop of calls ended with (a failure keeps its code) and from the results the mind wrote for calls that never got
        one. Empty for a turn with no words of the person (a heartbeat's own)."""
        said = next((str(m.get("content") or "") for m in messages if m["role"] == "user"
                     and not str(m.get("content") or "").startswith("[")), "")  # a note, the clock or BEAT_MARK
        said = " ".join(said.split())
        if not said:
            return ""
        if len(said) > GIST_WORDS:
            said = said[:GIST_WORDS].rstrip() + "…"
        names = {c.get("id"): str((c.get("function") or {}).get("name") or "?")
                 for m in messages for c in m.get("tool_calls") or []}
        calls: list[str] = []
        facts, unrun = "", []
        # A loop of calls (the turn's, or a confirmation's) ends at a message of the person or the mind; its last facts
        # line lists all of its calls, each earlier one a part of it.
        for message in [*messages, {"role": "user"}]:
            content = str(message.get("content") or "")
            at = content.rfind(TURN_FACTS)
            if message["role"] == "tool" and at >= 0:
                # Its body is gone with the turn.
                facts = _omitted(content[at + len(TURN_FACTS):].split("\n")[0].removesuffix("]"))
            elif message["role"] == "tool" and content in {NO_RESULT, NOT_RUN, NOT_RUN_AFTER, NOT_RUN_AFTER_KEYS}:
                ended = NO_RESULT_RAN if content == NO_RESULT else GIST_NOT_RUN
                unrun.append(f"{names.get(message.get('tool_call_id'), '?')} → {ended}")
            elif message["role"] == "user":
                calls += [facts] if facts else []
                calls += unrun
                facts, unrun = "", []
        return f"«{said}» → " + ("; ".join(calls) if calls else GIST_NO_CALLS)

    @staticmethod
    def _compact(messages: list[dict[str, Any]]) -> bool:
        """Each call's result among these messages (the ones that end with their turn's facts) keeps only those facts
        after COMPACTED; the calls stay, so none loses its result. Whether any result changed."""
        compacted = False
        for message in messages:
            content = str(message.get("content") or "")
            at = content.rfind(TURN_FACTS)
            if message["role"] == "tool" and at > len(COMPACTED):
                message["content"] = COMPACTED + _omitted(content[at:])  # w5: the facts no longer point at a body
                compacted = True
        return compacted

    def _turn_sizes(self) -> list[tuple[int, int, int]]:
        """Each turn of the conversation as (its first message, characters, tokens); the first turn takes in what comes
        before its clock (the note of a cut, a bench's history). Al máximo 1.3/1.4 (2026-10-22): the whole history went
        to /tokenize at every check, and the cut checked again after each turn it took out; now each turn's text is
        counted once and kept (their sum differs from the whole text's by a token at most where two turns meet), so a
        check counts only the turns that changed (the open one, the one before once its answer came) and a cut counts
        nothing more. The last reply's
        usage.prompt_tokens was not used: it does not count what came after that reply (a result, the clock, the
        request), and the template's own tokens are not the history's."""
        if not self.conversation:
            return []
        bounds = [0, *self._turn_starts()[1:], len(self.conversation)]
        texts = ["".join(json.dumps(m, ensure_ascii=False) for m in self.conversation[a:b])
                 for a, b in zip(bounds, bounds[1:])]
        if self.prefix_tokens:
            self._tokens = {t: self._tokens[t] if t in self._tokens else len(self.server.tokenize(t)) for t in texts}
        return [(a, len(t), self._tokens.get(t, 0)) for a, t in zip(bounds, texts)]

    def _bounds(self) -> tuple[int, int, int]:
        """The history's bounds (uso-51): turns, characters and the tokens the context leaves beside the prefix and the
        turn. The count and the characters grow with those tokens in proportion to HISTORY_TOKENS, never below
        HISTORY_TURNS and HISTORY_CHARS; before the warm-up the prefix is not known, and they are only those."""
        if not self.prefix_tokens:
            return HISTORY_TURNS, HISTORY_CHARS, 0
        room = self.server.context - self.prefix_tokens - TURN_ROOM_TOKENS
        scale = max(1.0, room / HISTORY_TOKENS)
        return int(HISTORY_TURNS * scale), int(HISTORY_CHARS * scale), room

    def _fits(self, turns: list[tuple[int, int, int]], share: float = 1.0, cut: bool = False) -> bool:
        """Whether these turns fit `share` of every bound (_bounds); what a cut keeps (`cut`), also what the server reads
        again in time (LlmServer.reread_tokens)."""
        count, chars, room = self._bounds()
        tokens = sum(t[2] for t in turns)
        return (len(turns) <= count * share and sum(t[1] for t in turns) <= chars * share
                and (not self.prefix_tokens or (tokens <= room * share and (not cut or tokens <= self.server.reread_tokens))))

    def _turn_starts(self) -> list[int]:
        return [i for i, m in enumerate(self.conversation)
                if m["role"] == "user" and str(m.get("content") or "").startswith(CLOCK_MARK)]

    @staticmethod
    def _web_queries(turn: dict[str, Any]) -> list[str]:
        """What a web page is read for (goal h-web): the person's words and the turn's web.search queries."""
        queries = [str(turn.get("text") or "")]
        for receipt in turn.get("receipts") or []:
            query = receipt.get("arguments", {}).get("query") if receipt.get("op") == "web.search" else None
            if isinstance(query, str):
                queries.append(query)
        return [q for q in queries if q.strip()]

    def continue_turn(self, request_id: Any, observation: str, final: bool = False,
                      beat: bool = False) -> dict[str, Any]:
        """The verified result of the call the App ran goes back as that call's tool message. ``final``: the App closes
        the turn (steps spent, engine down, or a confirmation waiting), so the model answers now in text from what the
        results show. ``beat``: the heartbeat's turn."""
        turn = self._beat if beat else self._turn
        if turn and not turn.get("awaiting") and turn["conv"] and turn["conv"][-1]["role"] == "tool":
            # R7-NB-1 (CU C03): the result is already in the turn and no decision came after it (the request ran past its
            # budget, and the turn ended with no words): the App asks for that decision again, and the model decides
            # from the results it has, without reading the same result in twice; in words when the mind had closed the
            # turn's calls itself (a refused repeat, the calculations' cap: _next's ``closed``).
            self._log("turn.continue", time.perf_counter(), None, kind="asked_again", operation=turn.get("calling"))
            turn["asked_again"] = True
            started, written = time.perf_counter(), turn.get("held_back")
            try:
                result = self._next(request_id, "turn.continue", turn, final=final or bool(turn.get("closed")))
            except TimeoutError:
                if written is None:
                    raise
                result = None
            if written is not None and (result is None or (result.get("kind") == "conversation" and not result.get("reply"))):
                # The App asks only once more: an answer the first request wrote, and the check held back, is all there is.
                self._log("turn.check", started, None, round=2, findings=[], kept=True, timed_out=True)
                return self._spoken_instead(request_id, "turn.continue", turn, written, None, started)
            return result
        if not turn or not turn.get("awaiting"):
            raise RuntimeError("no open turn to continue")
        turn["app_continued"] = True  # the App ran a call of this turn: a request past its time here is asked once more
        conv = turn["conv"]
        if (unsure := turn.get("unsure")) and unsure["id"] == turn["awaiting"]:
            del turn["unsure"]
            held = self._unsure_held(request_id, turn, unsure, observation)
            if held is not None:
                return held
        answered = turn["awaiting"]
        # Every call of the turn so far with how it ended, at the end of the newest result: where the model writes its
        # answer, the facts it may tell are together (it told «no pude abrir Steam» after Steam opened, «lo guardé»
        # after the typing failed, 2026-10-15 falsehood bench).
        done = turn.setdefault("done", [])
        calling = str(turn.get("calling", "?"))
        received = observation
        observation = self._their_answer_to(turn, calling, observation)
        # REM2 (REV13 A-1): the App kept waiting what the model's «yes», not theirs, reached it as «unclear»: the model
        # reads why (NOT_THEIR_YES); any other receipt (expired, nothing waits) as the App wrote it.
        theirs_not = turn.pop("not_their_yes", None) == answered and _status(observation) == "needs_confirmation"
        if calling == CONFIRM_OPERATION and _status(observation) == "needs_confirmation":
            # GUAM7 (E P1 de GUAM6): the call still waits and the result told the model to ask again; the question it
            # writes next is that, whatever it is (aid «say_once» does not take it for a repeat of its last answer).
            # GUAM8 (aviso 1 de RVQ11): a key of its own; «asked_again» is the App's second request, which the answer
            # check that runs out of time reads (it raises, it does not speak what it holds).
            turn["question_asked_again"] = True
        unnamed = turn.get("unnamed_yes") if theirs_not else None
        if theirs_not:
            observation = NOT_THEIR_YES
        if unnamed:
            # GUA10: their yes was read, but it does not reach this press (UNNAMED_YES): why, with its label.
            label, why, other, what = unnamed
            observation = json.dumps({"status": "rejected", "error": "not_their_yes",
                                      "reason": NOT_NAMED_YES.format(
                                          what=NAMED_YES_WHAT[what][0], how=NAMED_YES_WHAT[what][1].format(label=label),
                                          why=UNNAMED_YES[why].format(label=label, other=other)),
                                      "next": NOT_NAMED_YES_NEXT[what].format(label=label)
                                      + self._cancel_told(turn, label, what)}, ensure_ascii=False)
        if calling == "web.fetch":
            # Goal h-web: the model reads the lead and the paragraphs nearest to what was asked; the
            # answer check keeps the page as it came (received).
            observation = web_focus.focus(observation, self._web_queries(turn), json.loads(
                turn.get("calling_args") or "{}"))
        calling = CONFIRM["function"]["name"] if calling == CONFIRM_OPERATION else self.wires.name(calling)
        outcome = _outcome(observation, read=self.risk.get(calling) in READ_RISKS)
        if theirs_not:
            outcome = ((NOT_LABEL_SAID_REFUSED if unnamed[3] == "undone" else NOT_NAMED_YES_REFUSED).format(
                label=unnamed[0]) if unnamed else NOT_THEIR_YES_REFUSED)
        if outcome.startswith(VERIFICATION["unchanged"]) and _aid_on("same_call_closes") and _same_done(
                turn, calling, turn.get("calling_args"), VERIFICATION["readback"]):
            outcome = SET_BY_SAME + outcome[len(VERIFICATION["unchanged"]):]
        outcome += self._rings_said(calling, observation) + (
            self._routine_nothing_at(turn, calling, turn.get("calling_args"), observation)
            or self._routines_beside(calling, turn.get("calling_args"), str(turn.get("text") or "")))
        # Aid «result_dedup» (w6-lat): what the facts line below says of this result is not said in it again.
        compact = _aid_on("result_dedup")
        body = _deduplicated(observation, outcome) if compact else observation
        if _aid_on("local_day_part"):
            body = _local_day_parts(body)
        # Aid «short_refs» (PLAN_GENERAL C1; uso real: news addresses of ~500 tokens copied wrong, 11 s each): a long
        # address in a result reaches the model as a short reference, and the mind puts the address back in its calls.
        shown, made = self._shorten(body, compact) if _aid_on("short_refs") else (body, {})
        capped = 0
        if _aid_on("result_cap"):
            fitted, left_out = self._fit_result(shown)
            if left_out:
                # Plan c3: the cut is told in the call's line, as any part read (RESULT_CUT_TOLD).
                capped, outcome, shown = len(shown), _cut_told(outcome, left_out, len(shown)), fitted
        # Aid «confirm_names_call» (auditoría de la mente, w8, P5): an answer to a confirmation says which call it
        # answered («confirm_pending (filesystem_known_trash_named) → …»), here and in the clock; once its turn is cut,
        # «confirm_pending → completado y verificado» no longer said what was done. Only when the App said which call
        # waited (with the person's words) or the press answered the call the turn before had just asked.
        told = (f"{calling} ({turn['confirming']})" if calling == CONFIRM["function"]["name"] and turn.get("confirming")
                and _aid_on("confirm_names_call") else calling)
        entry, same = f"{told} → {outcome}", turn.get("last_call")
        # Grouped only when the result is the same too: a click that worked and then failed are two facts (round 2).
        turn["last_call"] = (calling, turn.get("calling_args"), outcome)
        # SEG15 (VIVS4 q633, q634): the call that still waits for the person's yes after this result, as the App says it
        # (needs_confirmation), whatever its line tells the model: a yes set aside (GUA10, «el sí no fue a una pregunta
        # que nombrara…») leaves it waiting all the same, and a press of its card answers it (confirm).
        turn["still_waits"] = ((turn.get("confirming") if calling == CONFIRM["function"]["name"] else calling)
                               if _status(received) == "needs_confirmation" else None)
        if done and same == turn["last_call"]:
            turn["repeats"] = turn.get("repeats", 1) + 1
            # Aid «effects_counted» (REPE1, VIVO9 R6: «schedule_alarms ×15 con los mismos argumentos → completado y
            # verificado» read as the one reminder asked, and «¡Listo!»): calls grouped here that acted say that each did.
            # Which have an effect: the catalog's «addsOnRepeat» is said only of those; a catalog without it, by risk.
            acted = tuple(VERIFICATION[kind] for kind in ACTED)
            effect = calling in self.adds if self.adds else self.risk.get(calling) not in READ_RISKS
            if _aid_on("effects_counted") and effect and outcome.startswith(acted):
                done[-1] = _t("{0} ×{1} con los mismos argumentos → {2}; fueron {1} llamadas y cada una actuó: {1} "
                              "veces, no una").format(told, turn['repeats'], outcome)
            else:
                done[-1] = _t("{0} ×{1} con los mismos argumentos → {2}").format(told, turn['repeats'], outcome)
        else:
            turn["repeats"] = 1
            done.append(entry)
        self._ran_add(told, outcome, turn["awaiting"])
        self._receipt(turn, calling, received, outcome)
        aids = _aids_seen(observation)
        named = json.loads(turn.get("calling_args") or "{}") if calling in {"app_open", "input_visible_controls"} else {}
        # Uso real: a look at another window (the browser's) came between the opening and the failures; the application
        # kept is the last one named that has places of its own.
        application = named.get("appId") or named.get("application") if isinstance(named, dict) else None
        if isinstance(application, str) and _fold(application) in APP_PLACES:
            turn["app_named"] = application
        note = ""
        if (calling == "app_open" and outcome.startswith(COMPLETED_OUTCOMES) and isinstance(application, str)
                and not named.get("place") and _aid_on("app_places_next")):
            self._opened_places = opened_places_note(application)
        if (calling in {"input_visible_click", "input_visible_controls"} and not outcome.startswith(COMPLETED_OUTCOMES)
                and turn.get("app_named") and not turn.get("places_told") and _aid_on("app_places_next")):
            note = places_note(turn["app_named"])
            if note:
                turn["places_told"] = True
                aids["app_places_next"] = note.strip()
        if (outcome.startswith(COMPLETED_OUTCOMES) and operation_of(str(turn.get("calling"))) in KNOWS_CALLS
                and _aid_on("app_knows")):
            knows = knows_note(observation, json.loads(turn.get("calling_args") or "{}"), self._today(), conv)
            if knows:
                note += knows
                aids["app_knows"] = knows.strip()
        if calling == "input_visible_click" and not turn.get("field_told") and _aid_on("field_focused_next"):
            field = field_note(observation, turn.get("calling_args"))
            if field:
                turn["field_told"] = True
                note += field
                aids["field_focused_next"] = field.strip()
        if ((outcome == WAITS_FOR_YES or outcome.startswith(COMPLETED_OUTCOMES))
                and any(self.wires.name(op) == calling for op in message_text.WRITES) and _aid_on("message_text_told")):
            told = message_told(json.loads(turn.get("calling_args") or "{}"))
            if told:
                note += told
                aids["message_text_told"] = told.strip()
        if calling == "file_write" and _aid_on("written_not_window"):
            # The receipts before this call's own (_receipt above put it last).
            written = written_note(observation, turn.get("receipts", [])[:-1])
            if written:
                note += written
                aids["written_not_window"] = written.strip()
        if (calling == self.wires.name("calculator.expression.evaluate") and outcome.startswith(COMPLETED_OUTCOMES)
                and _aid_on("unsourced_number")):
            # Encargo 35 (R18): the Windows Calculator's value, computed with a rate the model made up, was told as the
            # day's conversion; its expression's numbers nobody gave are said, as calculate's are.
            expression = str(json.loads(turn.get("calling_args") or "{}").get("expression") or "")
            unsourced = unsourced_note(expression, conv)
            if unsourced:
                note += unsourced
                aids["unsourced_number"] = unsourced.strip()
                turn.setdefault("unsourced", []).append(_unsourced_entry(expression, conv, _display_value(observation)))
        if (calling == self.wires.name("vision.describe") and outcome.startswith(COMPLETED_OUTCOMES)
                and _aid_on("vision_estimate")):
            note += VISION_ESTIMATE
            aids["vision_estimate"] = VISION_ESTIMATE.strip()
        if (calling == self.wires.name("browser.page.read") and outcome.startswith(COMPLETED_OUTCOMES)
                and _aid_on("read_after_navigation")):
            after_navigation = read_after_navigation_note(observation, turn.get("receipts", [])[:-1])
            if after_navigation:
                note += after_navigation
                aids["read_after_navigation"] = after_navigation.strip()
        if (outcome.startswith(_t("falló")) and _memory_off(observation) and "memory.enable" in self.wire_to_op.values()
                and calling != self.wires.name("memory.enable") and _aid_on("memory_off_next")):
            off = MEMORY_OFF_NOTE.format(enable=self.wires.name("memory.enable"))
            note += off
            aids["memory_off_next"] = off.strip()
            self._memory_was_off = True
        if calling == self.wires.name("memory.enable"):
            self._memory_was_off = False
        if outcome.startswith(_t("falló")) and _has_next(observation) and _aid_on("next_not_done"):
            note += NEXT_NOT_DONE
            aids["next_not_done"] = NEXT_NOT_DONE.strip()
        # Aid «same_call_next» (PLAN_GENERAL C2; uso real: the same click 5-7 times, a reload and a typing in turn): a
        # call made again in this turn with the same arguments and the same result (its content, _result_key),
        # whatever came between, is told as a fact with its options, once per turn (a loop of a look and a click repeats
        # both): a second time when it failed or stayed unsure, a third when it completed (SAME_CALL_FAILED_TOLD).
        seen = turn.setdefault("calls_seen", {})
        turn.pop("same_told_call", None)  # same_call_closes: only the model's next decision after the notice
        # Uso-108 (B4): vision and OCR of two captures of one image are the same call (the capture's id, in its arguments).
        called = _CAPTURE_ID.sub("capture_", str(turn.get("calling_args")))
        key = json.dumps([calling, called, _result_key(observation)], ensure_ascii=False)
        seen[key] = seen.get(key, 0) + 1
        told_at = SAME_CALL_TOLD if outcome.startswith(COMPLETED_OUTCOMES) else SAME_CALL_FAILED_TOLD
        if seen[key] == told_at and not turn.get("same_told") and _aid_on("same_call_next"):
            turn["same_told"] = True
            turn["same_told_call"] = [turn.get("calling"), _call_key(turn.get("calling_args"))]  # same_call_closes
            # Auditoría de la mente (w8): not the places again when app_places_next just told them in this result.
            options = SAME_CALL_CLOSED if final else SAME_CALL_OPTIONS + (
                same_call_places(turn.get("app_named"))
                if calling == "input_visible_click" and "app_places_next" not in aids else "")
            repeated = SAME_CALL_NOTE.format(call=calling, times=told_at, outcome=outcome, options=options)
            note += repeated
            aids["same_call_next"] = repeated.strip()
        # Aid «look_click_cap»: each click right after a look, by that look, what it saw and the click; a look waits for
        # the call after it.
        pairs = turn.setdefault("look_clicks", {})
        if calling == "input_visible_click" and turn.get("look"):
            pair = json.dumps([*turn["look"], _call_key(turn.get("calling_args"))], ensure_ascii=False)
            pairs[pair] = pairs.get(pair, 0) + 1
        turn["look"] = ([_call_key(turn.get("calling_args")), _result_key(observation)]
                        if calling == "input_visible_controls" else None)
        if made:
            aids["short_refs"] = sorted(made) if turn.get("private") else made
        if capped:
            aids["result_cap"] = capped  # the trace says which results the model read in part
        # GUA6: a close the application answered with its own dialog, whose buttons the receipt brings (stillOpen): the
        # dialog's short note, in this result (the dialog waits from now on); a click that answered it, what became of it.
        if _aid_on("dialog_note"):
            from .close_dialog import closed_dialog, pressed_dialog, prompted
            # GUA9 (RVT5 B2): in normal mode the close of a window with a document, and any click on the dialog BAXY's
            # close provoked, run after the person's «sí»: the result is confirm_pending's, of the call it confirmed.
            ran = str(turn.get("confirming") or "") if calling == CONFIRM["function"]["name"] else str(calling)
            ran = self.wire_to_op.get(ran, ran)
            told = self._dialog_told(closed_dialog(ran, observation))
            # GUA9 (Normal fiel, sec_gua6_ho_si): with the dialog just come up, the 4B chose its button in that same turn,
            # before the person had heard of it («No guardar» unasked 32 of 209, its question in the negative, «¿No
            # guardo el documento?», and «Sí, guárdalo» read as the yes: 2 discards the person did not ask). The
            # application asked the person: the turn's calls end here (the result says so, NO_MORE_CALLS) and the
            # model tells them, as when a call waits for their «sí»; their next words answer it. By form: this close's
            # own receipt, never their words. GUAR1 (RVT10 A3): closePrompted and stillOpen alone, not whether its
            # buttons, or the dialog itself, were read (a receipt with no «dialog» left the turn's tools open).
            final = final or prompted(ran, observation)
            pressed = pressed_dialog(ran, observation)
            if pressed is not None:
                # RVT1-revisión N1: answered in this turn, the dialog told at its start waits no more (dialog_close_again).
                # SEG15 (VIVS4 q637): another dialog its window shows now (dialogWaiting beside dialogClosed) is told after
                # it, as one a click brought.
                # SEG21: the Cancel the close's result named of this window's dialog, and the window still open.
                label, owner, open_ = pressed
                cancelled = open_ and self._close_cancel is not None and self._close_cancel[:2] == (owner, label)
                turn["dialog"] = None
                self._close_cancel = None
                told = "\n" + (DIALOG_CANCELLED_NOTE.format(label=label) if cancelled else
                               DIALOG_PRESSED_NOTE.format(label=label,
                                                          fate=DIALOG_OWNER_OPEN if open_ else DIALOG_OWNER_GONE)) + told
            if told:
                note += told
                aids["dialog_note"] = told.strip()
        line = _said_once(done) if _aid_on("facts_once") else done
        conv.append({"role": "tool", "tool_call_id": turn["awaiting"],
                     "content": shown + _t("\n[En este turno: ") + "; ".join(line) + "]" + note})
        # PRIV2: as it came, before old_bodies or a cut take it out of the conversation. PRIV4 (RVS41 A8, A4): only this
        # call and its result, never the whole conversation again (after «olvida todo» an old reading would come back).
        called = next((at for at in range(len(conv) - 1, -1, -1)
                       if any(c.get("id") == turn["awaiting"] for c in conv[at].get("tool_calls") or [])), 0)
        self._keep_recalled(conv[called:])
        # RAN_LAST: the result's «…Status» fields as the App gave them, kept for a question that may close the turn.
        self._last_completed = (answered, _status_fields(received)) if outcome.startswith(COMPLETED_OUTCOMES) else None
        turn["awaiting"] = None
        if aids:
            # What the aids told the model, a row of its own: the model's decision after it is the next row.
            self._log("turn.aid", time.perf_counter(), None, operation=turn.get("calling"),
                      aids=sorted(aids) if turn.get("private") else aids)
        if (answer := turn.pop("ring_answer", None)) is not None:
            # ALR4: what the receipt says of each ring, in a fixed sentence (ring_answer.told); any other receipt (one
            # still ringing, a failure, a confirmation) goes to the model as always.
            said = ring_answer.told(received, answer.action, answer.lang or self.lang)
            if said is not None:
                started = time.perf_counter()
                conv.append({"role": "assistant", "content": said})
                if self.foresee is not None:
                    try:
                        self.foresee(said, True)  # its voice is made while the App publishes it, as _next's words
                    except Exception:  # noqa: BLE001 - a failing look-ahead never fails the answer
                        pass
                return self._result(request_id, turn, None, None, "turn.continue", started, said)
        if (told := turn.pop("guide_call", None)) is not None and told[0] == "all":
            # RUT11 (REV11 B-4): one routine of every one done; the next, or all of them said in one sentence. A
            # receipt that is not completed goes to the model, with the ones done before it in the conversation.
            done = routine_guide.done_name(received, told[2])
            if done is not None and not final:
                turn["guide_done"].append(done)
                if turn["guide_rest"]:
                    return self._routine_call(request_id, turn, {"action": told[2], "name": turn["guide_rest"].pop(0)},
                                              told, time.perf_counter(), "turn.continue")
                said = routine_guide.told_all(told[2], told[1], turn["guide_done"])
                return self._guide_said(request_id, turn, said, "turn.continue", time.perf_counter())
            if done is None and not final and not turn["guide_done"] and not turn["guide_rest"]:
                # REM6 (REV15 B-2): the one routine asked about is gone (called by its id, nothing else was touched):
                # said by the name it was asked by, as the guide's other «not found».
                asked = turn.get("guide_named", {}).get(json.loads(turn.get("calling_args") or "{}").get("name"))
                said = routine_guide.told(received, told[2], told[1], asked, routines=self.routines) if asked else None
                if said is not None:
                    return self._guide_said(request_id, turn, said, "turn.continue", time.perf_counter())
        elif told is not None:
            # RUT7: the receipt of a fixed order's call or of the guide's create, in a fixed sentence from that receipt
            # (routine_guide.told); any other receipt (a failure it has no sentence for) goes to the model as always.
            said = routine_guide.told(received, *told, routines=self.routines)
            if said is not None:
                return self._guide_said(request_id, turn, said, "turn.continue", time.perf_counter())
        if (calling == self.wires.name("baxy.routines") and outcome.startswith(COMPLETED_OUTCOMES) and not final
                and json.loads(turn.get("calling_args") or "{}").get("action") == "run"):
            ran = self._routine_steps(request_id, turn, received)
            if ran is not None:
                return ran
        if final:
            # The App closes the turn (its step budget spent, the engine down, or a confirmation waiting for the
            # person): said where the model reads it, at the end of the last result, without a cause the mind does not
            # know.
            conv[-1]["content"] += NO_MORE_CALLS
        completed = outcome.startswith(COMPLETED_OUTCOMES)
        if turn["queue"] and not final and completed:
            turn.pop("same_told_call", None)  # chosen before the notice was read
            return self._result(request_id, turn, turn["queue"].pop(0), None, "turn.continue", time.perf_counter(), "")
        after = turn.pop("unsure_after", None)
        if (unsure := turn.pop("unsure", None)) and after == answered and not final and completed:
            # P2.40 with P2.43: the queued call held «unsure» goes to the App to be weighed once those before it ran;
            # one the mind refuses now (_repeat_refused, _unopened) enters the conversation and _result says why.
            turn.pop("same_told_call", None)  # chosen before the notice was read
            name = self.wire_to_op.get(unsure["wire"], unsure["wire"])
            if self._repeat_refused(turn, name, unsure) or self._unopened(turn, unsure):
                conv.append({"role": "assistant", "content": "", "tool_calls": [
                    {"id": unsure["id"], "type": "function", "function": {
                        "name": unsure["wire"], "arguments": json.dumps(unsure["arguments"], ensure_ascii=False)}}]})
            else:
                turn["unsure"] = unsure
                turn.setdefault("weighed", []).append((unsure["wire"], _call_key(unsure["arguments"])))
            return self._result(request_id, turn, unsure, None, "turn.continue", time.perf_counter(), "")
        says = turn.pop("routine_say", None)
        if says and completed and not final and not turn["queue"]:
            # RUT1: the last step of a routine completed, every one before it too (a failed one ends the queue above).
            return self._routine_said(request_id, turn, says, time.perf_counter())
        for call in turn["queue"]:
            conv.append({"role": "tool", "tool_call_id": call["id"], "content": NOT_RUN if final else _not_run_after(call)})
            turn.setdefault("receipts", []).append({
                "op": self.wire_to_op.get(call["wire"], call["wire"]), "tool": call["wire"],
                "arguments": call["arguments"], "observation": NOT_RUN, "outcome": GIST_NOT_RUN, "completed": False,
                "read": self.risk.get(call["wire"]) == "read_only"})
        turn["queue"] = []
        return self._next(request_id, "turn.continue", turn, final=final)

    def _unsure_held(self, request_id: Any, turn: dict[str, Any], call: dict[str, Any],
                     observation: str) -> dict[str, Any] | None:
        """P2.43: the App's answer to a call sent «unsure». Held, it did not run: the doubt asks the person with no tools
        unless the App says the kernel would not run it unasked (HELD_UNSURE): then it reads again with its tools.
        None: an App that does not know «unsure» ran it, so the call enters the conversation and is read as any."""
        try:
            told = json.loads(observation)
        except json.JSONDecodeError:
            told = None
        conv, turn["awaiting"] = turn["conv"], None
        if not isinstance(told, dict) or told.get("status") != "held":
            conv.append({"role": "assistant", "content": "", "tool_calls": [
                {"id": call["id"], "type": "function",
                 "function": {"name": call["wire"], "arguments": json.dumps(call["arguments"], ensure_ascii=False)}}]})
            turn["awaiting"] = call["id"]
            return None
        asks = told.get("outcome") != HELD_UNSURE
        if not asks:
            turn["reread"] = True
        conv.append({"role": "user", "content": (DOUBT_NOTE if asks else REREAD_NOTE).format(call=call["wire"])})
        self._log("turn.continue", time.perf_counter(), None, text=None if turn.get("private") else turn["text"],
                  kind="doubt_ask" if asks else "doubt_reread", operation=self.wire_to_op.get(call["wire"], call["wire"]),
                  arguments=None, content=None)
        # Decided again as the person's turn it doubted, as REREAD_NOTE and DOUBT_NOTE are after a doubt held in the mind.
        return self._next(request_id, "turn.decide", turn, final=asks)

    def _fit_result(self, shown: str) -> tuple[str, int]:
        """Aid «result_cap» (P0.10): a result past RESULT_TOKENS keeps the start that fits, marked where it ends
        (CUT_RESULT), before it is sent rather than after a refusal (_make_room); with how many of its characters are
        left out (0: it goes whole), which its facts line tells (RESULT_CUT_TOLD). Counted as the history counts, only
        with the server's tokenizer (a token is at least a character, so a shorter text is never counted). The call has
        already been counted as done when this runs, so a tokenizer that fails does not fail the turn: the result keeps
        RESULT_TOKENS characters, which fit."""
        if not self.prefix_tokens or len(shown) <= RESULT_TOKENS:
            return shown, 0
        try:
            tokens = len(self.server.tokenize(shown))
            if tokens <= RESULT_TOKENS:
                return shown, 0
            keep = len(shown) * RESULT_TOKENS // tokens
            while True:
                cut = shown[:keep] + CUT_RESULT
                tokens = len(self.server.tokenize(cut))
                if tokens <= RESULT_TOKENS or keep == 0:
                    return cut, len(shown) - keep
                keep = max(0, keep - (keep * (tokens - RESULT_TOKENS) // tokens) - 1)
        except (OSError, http.client.HTTPException, RuntimeError, ValueError, KeyError) as error:
            self._log("turn.result_cap", time.perf_counter(), None, error=type(error).__name__)
            keep = RESULT_TOKENS - len(CUT_RESULT)
            return shown[:keep] + CUT_RESULT, len(shown) - keep

    def _their_answer_to(self, turn: dict[str, Any], calling: str, observation: str) -> str:
        """PRIV5 (RVS43 A2): the result of a call the App holds for a memory name (cause «memory_name»), and the card's
        or confirm_pending's answer to it, say what the person's answer is to: running that call, not what they asked.
        Only the App's typed fields are read; the result goes on as it came otherwise."""
        try:
            facts = json.loads(observation)
        except json.JSONDecodeError:
            return observation
        if not isinstance(facts, dict):
            return observation
        if calling != CONFIRM_OPERATION:
            held = facts.get("status") == "needs_confirmation" and facts.get("cause") == RECALLED_CAUSE
            self._recalled_waits = self.wires.name(calling) if held else None
            if not held:
                return observation
            facts["theirAnswer"] = RECALLED_HELD.format(self._recalled_waits)
        elif (turn.get("confirming") and turn["confirming"] == self._recalled_waits
              and facts.get("status") in ("completed", "cancelled")):
            self._recalled_waits = None
            facts["theirAnswer"] = (RECALLED_YES if facts["status"] == "completed" else RECALLED_NO).format(
                turn["confirming"])
        else:
            return observation
        return json.dumps(facts, ensure_ascii=False, separators=(",", ":"))

    def confirm(self, request_id: Any, approve: bool, label: str) -> dict[str, Any]:
        """The person pressed Sí or No on a pending confirmation: their answer (the button's label) and the
        confirm_pending call it stands for enter the conversation as they are, with no model call in between."""
        started = time.perf_counter()
        # The press answers the card of the call the turn before had just asked (its last result waits for the «sí»): its
        # own, or the one an unclear answer of that turn left waiting (its confirm_pending's result waits too). SEG15: or
        # a yes of the model's set aside (GUA10), whose result the App wrote as waiting too.
        turn = self._turn or {}
        confirming = turn.get("still_waits")
        self._close_open_calls()
        call_id = self._new_id("confirm")
        answer = {"answer": "yes" if approve else "no"}
        self.conversation.append({"role": "user", "content": label})
        self.conversation.append({"role": "assistant", "content": "", "tool_calls": [
            {"id": call_id, "type": "function",
             "function": {"name": CONFIRM["function"]["name"], "arguments": json.dumps(answer)}}]})
        self._turn = {"conv": self.conversation, "queue": [], "awaiting": call_id, "text": label,
                      "calling": CONFIRM_OPERATION, "confirming": confirming}
        self._log("turn.confirm", started, None, text=label, kind="action", operation=CONFIRM_OPERATION,
                  arguments=answer)
        return {"type": "turn.result", "id": request_id, "kind": "action", "operation": CONFIRM_OPERATION,
                "arguments": answer, "reply": "", "question": ""}

    def _make_room(self, conv: list[dict[str, Any]], final: bool = False) -> bool:
        """One step of room for an open turn past the context, whether there was one: the earlier turns' results leave
        out their bodies, else the oldest earlier turn goes, else the open turn's results but the newest leave out
        theirs, else those of the newest's loop also leave out their facts lines (the newest's lists every call of its
        loop), else, for the last answer only, the newest leaves out its body too. All in place: the person's open turn
        is this same conversation."""
        starts = [i for i, m in enumerate(conv)
                  if m["role"] == "user" and str(m.get("content") or "").startswith(CLOCK_MARK)]
        if conv is self.conversation and len(starts) > 1:
            if not self._compact(conv[:starts[-1]]):
                self._drop(starts[1], 1)
            return True
        begin = starts[-1] if starts else 0
        results = [m for m in conv[begin:] if m["role"] == "tool" and TURN_FACTS in str(m.get("content") or "")]
        if self._compact(results[:-1]):
            return True
        # H6 (holdout v5 V5F028/V5F029): each left-out result kept its own facts line, and each lists every call of its
        # loop before it, so they grew with the square of the calls (14 of them, 5.1k tokens at a log's 15th page) and
        # the last answer did not fit: no answer at all. The newest's line says them all; a loop starts at the last
        # message of the person (or a note) before it.
        loop = max([i for i in range(begin, len(conv)) if conv[i]["role"] == "user"], default=begin)
        bare = False
        for message in conv[loop:]:
            content = str(message.get("content") or "")
            if (message["role"] == "tool" and message is not (results[-1] if results else None)
                    and content.startswith(COMPACTED) and TURN_FACTS in content):
                message["content"] = COMPACTED
                bare = True
        # The last answer always comes: its newest result leaves out its body too (its facts stay, said as omitted).
        return bare or (final and self._compact(results[-1:]))

    def _after_server_error(self, request_id: Any, stage: str, turn: dict[str, Any], code: int,
                            started: float) -> dict[str, Any]:
        """Uso real 2026-11-03 (F4): llama-server answered a decision with a 5xx even after its retry (LlmServer._open),
        and the turn ended with nothing said. The model is asked once for its answer in words only (SERVER_ERROR_NOTE;
        a call cannot be sampled then, so a reply whose call the server failed to read cannot come back); every word
        is its own. If that fails as well, the failure reaches the App (decision_unavailable), as before."""
        turn["server_failed"] = True
        self._log(stage, started, None, kind="server_error", code=code, operation=None, arguments=None, content=None)
        note = {"role": "user", "content": SERVER_ERROR_NOTE.format(code=code)}
        conv = turn["conv"]
        conv.append(note)
        try:
            return self._next(request_id, stage, turn, final=True)
        finally:
            # The note was for that one answer, as the check's (_check_answer).
            for index in range(len(conv) - 1, -1, -1):
                if conv[index] is note:
                    del conv[index]
                    break

    def _next(self, request_id: Any, stage: str, turn: dict[str, Any], final: bool = False) -> dict[str, Any]:
        started = time.perf_counter()
        self._turned = True
        conv = turn["conv"]
        # Pedido del dueño 2026-11-02 («arregla el problema del contexto»): inside a long turn room was made only after
        # llama-server refused the prompt (400) or cut the answer («Listo,»). The turn's last reply says how full the
        # context is; with one more result and the answer it would not fit, so room is made before this request. The
        # refusal and the cut answer below still catch what this estimate misses.
        used = turn.pop("used", 0)
        if (used and self.server.context and used + RESULT_TOKENS + DECISION_TOKENS > self.server.context
                and self._make_room(conv, final)):
            self._log(stage, started, None, kind="context_shrunk", operation=None, arguments=None, content=None)
        messages = [{"role": "system", "content": self._system(bool(turn.get("beat")))}, *self._history(self._seen(turn))]
        body = {"messages": messages, "tools": self.tools, "max_tokens": DECISION_TOKENS, "parallel_tool_calls": True,
                "chat_template_kwargs": {"enable_thinking": False},
                **self._decide_sampling(),
                # A fixed seed: the same conversation gets the same decision, so two runs of a bench differ by the
                # change measured, not by sampling noise (±3 of 90 without it). Review 2026-10-22: BAXY_RENEW_SEED moves
                # it, to measure that noise (0 by default).
                "seed": self.seed}
        self._thinking(body)
        # INT36G (VIVO21: «borra la de las 10:00» took ~70 s): baxy.routines has no arguments either (RUT7), and the 4B
        # wrote «baxy_routines {}» over and over to DECISION_TOKENS (768 tokens, ~20 s on the PC); only the first call
        # opens the guide, the ones after it are not run.
        again = self._stubs | ({self.wires.name("baxy.routines")} if "baxy.routines" in self.wire_to_op.values() else set())
        if again:
            # MUS1 (VIVO13, «Lee la página …» in Esencial: the offer took 84-87 s): a stub has no arguments, and the 4B
            # wrote «web_fetch {}» 37 times over, to DECISION_TOKENS (768 tokens, 78 s). The request stops where another
            # call to a stub would begin after a call (the model's call format, its chat template: MOD3): the first call
            # and everything before it are as they were; a call to a tool that does nothing, again, is never written.
            stops = [stop for wire in sorted(again)
                     if self.call_format is not None and (stop := self.call_format.stub_again(wire))]
            if stops:
                body["stop"] = stops
        if self._doubted(stage, turn, final):
            # The decision's own token probabilities, for its doubt (doubt.py, System One) and the trace: same call, no
            # other pass. Al máximo 9.5 (2026-10-22): only where the doubt is read; elsewhere (turn.continue, the last
            # answer, the heartbeat) the server sorted the vocabulary at every token for a doubt only the trace kept,
            # which those rows no longer carry (−20 to −100 ms per call, expected).
            body.update(logprobs=True, top_logprobs=10)
        if final:
            turn["closed"] = True  # R7-NB-1: a decision asked for again (continue_turn) keeps it
            # The last answer of an exhausted turn is words only. The tools stay, so the cached prefix (37k tokens)
            # is not evicted by a shorter prompt (llama.cpp PR #24176: a restore re-reads ~4k tokens; measured 2.3-3.6 s
            # on the next order). tool_choice none alone still let Qwen3.5 write a call as XML text that reached the
            # person (llama.cpp #20837; 2026-10-15 E017): the token that opens a call cannot be sampled.
            body["tool_choice"] = "none"
            body["logit_bias"] = [[token, False] for token in self.call_tokens]
        try:
            # Al máximo 9.4: a person's turn streams to the voice, which synthesizes an answer's first sentence while
            # the rest is written (only while it is words; a call dropped what it foresaw); nothing sounds before the
            # App publishes it. Not the decision whose doubt is read (_doubted): its token probabilities are not all
            # sent when streamed (LlmServer.chat). Never a heartbeat.
            streams = self.foresee is not None and not turn.get("beat") and not self._doubted(stage, turn, final)
            reply = self.server.chat(body, on_text=self.foresee) if streams else self.server.chat(body)
        except urllib.error.HTTPError as error:
            if 500 <= error.code < 600 and not turn.get("server_failed"):
                return self._after_server_error(request_id, stage, turn, error.code, started)
            # llama-server refuses a prompt past its context with HTTP 400. Al máximo 1.2 (2026-10-22): its earlier
            # results were cut and the model answered in words at once (15 context_shrunk in the trace, each one ended
            # its mission); now room is made a step at a time (_make_room, said where the model reads) and the turn goes
            # on as it was. With no room left to make, the refusal reaches the App.
            if error.code != 400 or not self._make_room(conv, final):
                raise
            self._log(stage, started, None, kind="context_shrunk", operation=None, arguments=None, content=None)
            return self._next(request_id, stage, turn, final=final)
        # Uso real 02-11 (and 13 finals since 31-10): a prompt that fits but leaves the answer no room is not refused;
        # the context fills while the answer is written and it ends at «length» before the max_tokens asked for
        # (53,245 + 3 tokens: the person got «Listo,»). Room is made as for the 400 and it is written again; what the
        # voice foresaw of the cut answer is dropped.
        usage = reply.get("usage") or {}
        if not final and self._cut_call(reply, DECISION_TOKENS):
            # DIAX18: the decision was writing a call when it reached its cap. It is asked again with more room, once,
            # within what the context leaves; what the voice foresaw of the first is dropped (a call says nothing).
            room = LONG_CALL_TOKENS
            if self.server.context and usage.get("prompt_tokens"):
                room = min(room, int(self.server.context) - int(usage["prompt_tokens"]) - 1)
            if room > DECISION_TOKENS:
                if streams:
                    self.foresee(None, True)
                self._log(stage, started, reply, kind="call_cut_longer", operation=None, arguments=None, content=None)
                body = {**body, "max_tokens": room}
                reply = self.server.chat(body)
                usage = reply.get("usage") or {}
        if (reply["choices"][0].get("finish_reason") == "length"
                and 0 <= int(usage.get("completion_tokens", body["max_tokens"])) < body["max_tokens"]
                and self._make_room(conv, final)):
            if streams:
                self.foresee(None, True)
            self._log(stage, started, None, kind="context_shrunk", operation=None, arguments=None, content=None)
            return self._next(request_id, stage, turn, final=final)
        # What this reply says the context holds now (the prompt it read and what it wrote): the next request of the
        # turn weighs it before it is sent (below, at the start of _next).
        turn["used"] = int(usage.get("prompt_tokens") or 0) + int(usage.get("completion_tokens") or 0)
        timings = reply.get("timings") or {}
        if 0 < int(timings.get("prompt_n") or 0) <= NOTICE_SHORT_READ and int(timings.get("predicted_n") or 0) > 0:
            cost = (float(timings.get("prompt_ms") or 0.0) + NOTICE_WRITTEN * float(timings.get("predicted_ms") or 0.0)
                    / int(timings["predicted_n"])) / 1000
            self._notice_budget = min(NOTICE_MOST_S, max(NOTICE_SECONDS, cost * NOTICE_MARGIN))
        elif not timings and isinstance(took := getattr(self.server, "took_s", None), (int, float)):
            # A server that says no llama-server timings (the translator: a company's API or Ollama, src/baxy_mind/external_model.py)
            # still answers a notice in about what a decision takes there: the same conversation, its cache, a few words. Without
            # this its notices had 1.5 s and none arrived, and with any other model BAXY said nothing during a mission (pedido del
            # dueño 2026-11-08). What it took is the server's own reading (LlmServer.took_s).
            self._notice_budget = min(NOTICE_MOST_S, max(NOTICE_SECONDS, took * NOTICE_MARGIN))
        message = reply["choices"][0]["message"]
        content = (message.get("content") or "").strip()
        calls = []
        for index, call in enumerate(message.get("tool_calls") or []):
            wire = call["function"]["name"]
            raw = call["function"].get("arguments") or "{}"
            try:
                arguments = json.loads(raw)
            except json.JSONDecodeError:
                arguments = None
            if not isinstance(arguments, dict):
                # Not an object: it travels as written, so the rejection says what the model gave.
                arguments = {"unparsedArguments": raw}
            calls.append({"id": call.get("id") or self._new_id("call"), "wire": wire, "arguments": arguments})
        # LIM12H (CEN178 cen-c-programa s2: after SOURCE_NOTE, file.write to a path the model made up; c129-V3 s1, a read
        # of app.installed): the round the note brings ends only in a read of the network (read_only with the network
        # effect, as the catalog weighs the tool) or in words. Any other call is dropped unrun, nothing of it enters the
        # conversation, and the draft is spoken: what the answer would have been without the note.
        # LIM12I (RVS42 B1): the mark lasts the whole round of the note (_check_answer takes it away when that round
        # returns), so a reply that comes after one that did not run (cut, held by a doubt, an offer unanswered) is read
        # the same way, and so is the call layer 2 writes in its place (below). A1: a read of the network and nothing else.
        draft = turn.get("source_noted")
        if draft is not None and (acts := self._past_reading(calls)):
            return self._source_act_dropped(request_id, stage, turn, draft, acts, reply, started)
        if calls and not final and self._cut_call(reply, body["max_tokens"]):
            # DIAX18: still cut with the larger budget (or no room for it). Nothing of this reply runs, and the model
            # reads why where a result goes: the kernel would blame the arguments of a call that only ended too soon.
            # A second cut in the turn ends it in words.
            conv.append({"role": "assistant", "content": content, "tool_calls": [
                {"id": c["id"], "type": "function",
                 "function": {"name": c["wire"], "arguments": json.dumps(c["arguments"], ensure_ascii=False)}}
                for c in calls]})
            cut = json.dumps({"status": "not_run", "error": "call_cut_at_length",
                              "observed": {"next": CUT_CALL.format(tokens=body["max_tokens"])}}, ensure_ascii=False)
            for c in calls:
                conv.append({"role": "tool", "tool_call_id": c["id"], "content": cut})
            turn["cut"] = turn.get("cut", 0) + 1
            self._log(stage, started, reply, text=None if turn.get("private") else turn["text"], kind="call_cut",
                      operation=self.wire_to_op.get(calls[-1]["wire"], calls[-1]["wire"]), arguments=None, content=None)
            return self._next(request_id, stage, turn, final=turn["cut"] >= 2)
        if calls and not final and (offered := self._offered(turn, calls)):
            # G10 (aid «offer_unanswered»): nothing of this reply runs; the model decides again, told why (OFFER_NOTE).
            wire, values = offered
            conv.append({"role": "user", "content": OFFER_NOTE.format(
                call=wire, values=", ".join(f"«{value}»" for value in values))})
            self._log(stage, started, reply, text=None if turn.get("private") else turn["text"],
                      kind="offer_unanswered", operation=self.wire_to_op.get(wire, wire), arguments=None,
                      content=None)
            return self._next(request_id, stage, turn)
        held, note = (calls[0],self._held(stage, turn, final, calls[0], reply, body)) if calls else (None, None)
        # P2.40 (C16 M11): the calls queued behind the first run without the model deciding again, so one the kernel
        # would run unasked goes by the same rule, with its own doubt ([app_open, system_power] never asked); in Bypass,
        # so does one the App weighs with its arguments (P2.43: a click on «Enviar» or on «Siguiente»), not one that only
        # reads, is undone, or the kernel confirms in Bypass too.
        for nth, call in enumerate(calls[1:], 1):
            if note is None and (self._unasked(call["wire"]) or _bypass() and self.risk.get(call["wire"]) not in (
                    "read_only", "low_reversible") and "bypass" not in (self.confirms.get(call["wire"]) or ())):
                held, note = call, self._held(stage, turn, final, call, reply, body, nth)
        if isinstance(note, dict):
            # Layer 2 «corrige»: the decision model's tool, with the arguments the model itself wrote for it, replaces
            # the action the model doubted (and anything queued behind it, chosen on the same misreading). Review
            # 2026-10-22 (and B-MED-8): the words it wrote for the doubted call go with it, and the row says whose doubt
            # it carries (doubt_of) beside the operation that runs.
            turn["doubt_of"] = self.wire_to_op.get(held["wire"], held["wire"])
            at = calls.index(held)  # the calls before a queued one held were not doubted: they stay, with their words
            calls, note, content = [*calls[:at], note], None, content if at else ""
            if draft is not None and (acts := self._past_reading(calls)):
                return self._source_act_dropped(request_id, stage, turn, draft, acts, reply, started)
        if note is UNSURE:
            # P2.43: the doubted call goes to the App to be weighed with its arguments, not run; it enters the
            # conversation only if an App that does not know «unsure» ran it (continue_turn). One the mind itself
            # refuses (_repeat_refused, _unopened) takes the usual way, which tells the model why. P2.40: held queued
            # behind others, those were not doubted: they run first, with their words, and it is weighed after them.
            name, at = self.wire_to_op.get(held["wire"], held["wire"]), calls.index(held)
            if at or not self._repeat_refused(turn, name, held) and not self._unopened(turn, held):
                turn["unsure"] = held
                if not at:
                    turn.setdefault("weighed", []).append((held["wire"], _call_key(held["arguments"])))
                    return self._result(request_id, turn, held, reply, stage, started, "")
                # Queued, it is weighed (or refused, continue_turn) only once those before it ran.
                calls, turn["unsure_after"] = calls[:at], calls[at - 1]["id"]
            note = None
        if note:
            # System One: the model was not sure of this action (layer 0), or was unsure and the decision model chose
            # otherwise (layer 2). Nothing runs; it is told so where it reads (the call it nearly made never enters the
            # conversation). After layer 0 or 2 it decides again with its tools, once (REREAD_NOTE, DOUBT_OTHER_NOTE); a
            # note that ends in ASK_ONLY (an unsure «sí», a call the kernel would run unasked) only asks the person, in
            # its own words, what they want.
            conv.append({"role": "user", "content": note})
            reread = not note.endswith(ASK_ONLY)
            doubted = self.wire_to_op.get(held["wire"], held["wire"])
            if doubted.startswith("memory."):
                turn["private"] = True  # review 2026-10-22: the words meant for memory, as after a memory call
            self._log(stage, started, reply, text=None if turn.get("private") else turn["text"],
                      kind="doubt_reread" if reread else "doubt_ask", operation=doubted, arguments=None, content=None,
                      call_index=calls.index(held))
            return self._next(request_id, stage, turn, final=not reread)
        if calls:
            calls = [self._message_written(turn, call) for call in calls]
            conv.append({"role": "assistant", "content": content, "tool_calls": [
                {"id": c["id"], "type": "function",
                 "function": {"name": c["wire"], "arguments": json.dumps(c["arguments"], ensure_ascii=False)}}
                for c in calls]})
            turn["queue"] = calls[1:]
            return self._result(request_id, turn, calls[0], reply, stage, started, content)
        if not final and formats.written_call(content, self.call_format, self._wires(), self.text_calls_by_form()):
            # Review 2026-10-22: a call llama-server could not parse stays as text in content, and it reached the person
            # as BAXY's words. It is a failed call: the model answers in words, where a call cannot be written. MOD3: by
            # its form in this model's format (Qwen3.5: «<tool_call>», «<function=») or as JSON (call_format).
            self._log(stage, started, reply, text=None if turn.get("private") else turn["text"], kind="malformed_call",
                      operation=None, arguments=None, content=None)
            return self._next(request_id, stage, turn, final=True)
        if final and self.text_calls_by_form() and formats.written_call(content, self.call_format, self._wires()):
            # MOD3 (MOD2 «llamada en texto»: with a model whose call opening is no token of its own, nothing keeps the
            # words-only answer from being a call written as text, and it reached the person and the voice): it is
            # given back to the model as what it is, once (TEXT_CALL_NOTE), and it answers again in words; one written
            # again is not said (the turn ends with no words), as a call never is.
            again = bool(turn.get("text_call"))
            self._log(stage, started, reply, text=None if turn.get("private") else turn["text"],
                      kind="text_call_dropped" if again else "text_call", operation=None, arguments=None, content=None)
            if not again:
                turn["text_call"] = True
                note = {"role": "user", "content": TEXT_CALL_NOTE}
                conv.append(note)
                try:
                    return self._next(request_id, stage, turn, final=True)
                finally:  # read for this answer only, as DATED_NOTE: it does not stay in the conversation
                    for index in range(len(conv) - 1, -1, -1):
                        if conv[index] is note:
                            del conv[index]
                            break
            content = ""
        if not content and not final and stage == "turn.continue" and not turn.get("beat"):
            # After a call the model wrote nothing and called nothing: an empty reply is a failed turn that never tells
            # what ran (round 2, as an empty ask_user), so it answers in words from the results.
            return self._next(request_id, stage, turn, final=True)
        if (content and stage == "turn.decide" and not final and not turn.get("beat") and not turn.get("answering")
                and not turn.get("dated") and not turn.get("receipts") and _aid_on("dated_search")
                and self._dated(turn["text"]) and not self._recalled_any(_parts(turn["text"]), names=True)):
            turn["dated"] = True
            self._log("turn.dated", started, None)
            return self._look_up_first(request_id, stage, turn, body, reply, started)
        if (content and stage == "turn.decide" and not final and not turn.get("beat") and not turn.get("answering")
                and not turn.get("named") and not turn.get("receipts") and not turn.get("private")
                and _aid_on("named_fact") and self.system_one is not None and self.system_one.ready
                and self._unkept(self._names_said(turn["text"], content) & {_asked_about(turn["text"])})):
            looked = self._named_fact(request_id, stage, turn, body, reply, started)
            if looked is not None:
                return looked
        if (content and stage == "turn.decide" and not final and not turn.get("beat") and not turn.get("answering")
                and not turn.get("unsure_fact") and not turn.get("receipts") and not turn.get("private")
                and _aid_on("unsure_fact") and "web.search" in self.wire_to_op.values()
                and (unsure := unsure_fact_words(reply)) and self._unkept(_named_back(turn["text"], content))):
            turn["unsure_fact"] = True
            self._log("turn.unsure", started, None, words=len(unsure))
            return self._look_up_first(request_id, stage, turn, body, reply, started)
        if (content and not turn.get("beat") and not turn.get("said_again") and not turn.get("question_asked_again")
                and not any(r.get("completed") for r in turn.get("receipts") or [])
                and _aid_on("say_once") and self._said_last(conv, content, turn.get("unheard") or ())):
            return self._say_otherwise(request_id, stage, turn, content, reply, started)
        if (content and turn.get("ringing") and not turn.get("ring_told") and not turn.get("beat")
                and not turn.get("closed")
                and not any(_answered_ring(r) for r in turn.get("receipts") or [])):
            turn["ring_told"] = True
            conv.append({"role": "user", "content": RINGING_STILL_NOTE.format(rings=turn["ringing"])})
            self._log("turn.ringing", started, None)
            return self._next(request_id, stage, turn)
        if content and not turn.get("beat") and _aid_on("answer_check"):
            checked = self._check_answer(request_id, stage, turn, content, reply, started)
            if checked is not None:
                return checked
        if content:
            conv.append({"role": "assistant", "content": content})
            if not streams and self.foresee is not None and not turn.get("beat"):
                # Al máximo V2 (2026-10-22): words that came whole, not streamed (the decision whose doubt is read),
                # never reached the voice's look-ahead (first sound p50 966 ms, p90 2,388): their first sentence is
                # synthesized now, while the App publishes them; it still sounds only when the App asks (voice.speak).
                try:
                    self.foresee(content, True)
                except Exception:  # noqa: BLE001 - a failing look-ahead never fails the answer
                    pass
        return self._result(request_id, turn, None, reply, stage, started, content)

    @staticmethod
    def _dated(text: str) -> bool:
        """Whether the person asks for a fact memory confuses: about something of a given year (a question whose only
        number is a year), or a curiosity."""
        folded = _fold(text)
        return ((bool(_YEAR_ALONE.match(text)) and ("?" in text or bool(_ASKS.match(folded))))
                or bool(_CURIOUS.search(folded)))

    @classmethod
    def _names_said(cls, text: str, content: str) -> set[str]:
        """The person's words, folded, that the answer says in a sentence that is not a question (a question tells no
        fact) and either of them wrote as a name: with a capital past the start of a sentence (aid «named_fact»). PC-L
        review 2026-10-27: the voice may come in lowercase, and the model still writes a name with its capital."""
        told = " ".join(sentence for sentence in _TOLD.findall(content) if not sentence.rstrip().endswith("?"))
        said, said_names = cls._words_and_names(text)
        words, names = cls._words_and_names(told)
        return (said_names | names) & said & words

    def _unkept(self, names: set[str]) -> bool:
        """Whether there are names and none is one memory gave in this session (privacy review 2026-10-27: a contact
        recalled in an earlier turn is the person's, never a web query). PRIV2: as the mind kept it (_keep_recalled),
        not as the conversation still shows it."""
        return bool(names) and not self._recalled_any(names)

    def _recalled_any(self, words: set[str], names: bool = False) -> bool:
        """PRIV2: whether any of these folded words is one memory gave in this session; ``names`` (PRIV3, RVS39 A5): one
        of the names it gave, not any word («para», «costa»). Kept as it comes (continue_turn with its own call and
        result, end_beat, load_session; RVS39 A9, RVS41 A8), never read again from the whole conversation."""
        return bool(words & (self._recalled_names if names else self._recalled))

    def _keep_recalled(self, messages: list[dict[str, Any]], taken_up: bool = False) -> None:
        """PRIV2 (privacy): the words, folded, a memory call among these messages kept (memory_save's name, a value its
        result does not say back) and returned, into what the guards compare (_recalled). Only compared: kept in the
        process for the session, never in the conversation or the trace, so a body left out later (old_bodies), a cut
        turn or what a heartbeat that acted read (end_beat) is still memory's; only its names go with the session's own
        state (PRIV3, export_session; PRIV4, RVS41 A4), and «olvida todo» empties it (forget_trace). ``taken_up`` (load_session, a session kept without them): in a kept session what was left out
        or cut before it was kept, and what a heartbeat read, are gone; what BAXY said after a memory call or in a
        heartbeat stands for them, and a cut turn's line that names a memory call."""
        wires = [wire for wire, op in self.wire_to_op.items() if op.startswith("memory.")]
        called: dict[str, str] = {}  # each id's latest call (ids may repeat): a result is that call's
        read = False
        for message in messages:
            content = str(message.get("content") or "")
            for call in message.get("tool_calls") or []:
                wire = call["function"]["name"]
                called[call["id"]] = wire
                if wire in wires:
                    read = True
                    if self.risk.get(wire) != "read_only":  # what it keeps; a read's arguments are only what it asked
                        self._keep_text(_values_text(call["function"].get("arguments")))
            if message.get("role") == "tool" and called.get(message.get("tool_call_id")) in wires:
                # Its body, not the mind's own facts line after it (the call's name and how it ended), nor its own line
                # for a body left out (PRIV3, RVS39 B2: «Resultado omitido…»); the facts line as continue_turn writes it.
                at = max(content.rfind(TURN_FACTS), content.rfind(_t("\n[En este turno: ")))
                body = content[:at] if at >= 0 else content
                if not body.startswith(COMPACTED):
                    self._keep_text(_values_text(body))
            elif not taken_up:
                continue
            elif message.get("role") == "user" and (content.startswith(CLOCK_MARK) or content == BEAT_MARK):
                read = content == BEAT_MARK
            elif message.get("role") == "user" and content.startswith(TRIMMED[:TRIMMED.index(":")]):
                for line in content.split(GIST_LINE)[1:]:
                    said = re.match(r"«(.*?)» → ", line)
                    if said and any(re.search(rf"(?<!\w){re.escape(wire)}(?!\w)", line) for wire in wires):
                        self._keep_text(said.group(1))
            elif message.get("role") == "assistant" and read:
                self._keep_text(content, starts=False)

    def _keep_text(self, text: str, starts: bool = True) -> None:
        """PRIV2: a text memory gave into what the guards compare: its words, folded, and those of four letters or more
        it writes with a capital, the names a call would send out, each part of a word apart (PRIV3, RVS39 A7:
        «Telmira's», «Telmira-Brumavel»). ``starts`` (PRIV3): whether the word that opens a sentence is a name too, as
        in what memory gave («Telmira es mi prima»); not in what BAXY said, taken up for it (RVS39 A4: «Mañana…»)."""
        self._recalled |= {_fold(word) for word in _WORDS.findall(text)}
        self._recalled_names |= _text_names(text, starts)

    @staticmethod
    def _words_and_names(text: str) -> tuple[set[str], set[str]]:
        """The words of a text, folded, and those written as a name: with a capital past the start of a sentence."""
        words: set[str] = set()
        names: set[str] = set()
        for sentence in _SENTENCES.split(text):
            found = _WORDS.findall(sentence)
            words.update(_fold(word) for word in found)
            names.update(_fold(word) for word in found[1:] if word[0].isupper())
        return words, names

    def _named_fact(self, request_id: Any, stage: str, turn: dict[str, Any], body: dict[str, Any],
                    reply: dict | None, started: float) -> dict[str, Any] | None:
        """Aid «named_fact»: System One judges between the words and web_search; its web_search is looked up as a
        dated question is, and None leaves the words as they are."""
        turn["named"] = True
        if not any(t["function"]["name"] == "web_search" for t in self.tools):
            return None
        # PC-L review 2026-10-27 (privacy): who or what the person keeps in memory (a contact) is an option of its own,
        # never looked up on the web.
        options = {t["function"]["name"]: short(t["function"]["description"]) for t in self.tools
                   if t["function"]["name"] in ("web_search", "memory_recall")}
        options[ANSWER] = OPTION_TEXT[ANSWER]
        judged = self.system_one.choose(turn["text"], self._said(), options)  # type: ignore[union-attr]
        self._judged = {"options": list(options), **judged} if judged else {"options": list(options), "choice": None}
        self._log("turn.named", started, None)
        if not judged or judged["choice"] != "web_search":
            return None
        return self._look_up_first(request_id, stage, turn, body, reply, started)

    def _look_up_first(self, request_id: Any, stage: str, turn: dict[str, Any], body: dict[str, Any],
                       reply: dict | None, started: float) -> dict[str, Any]:
        """Aid «dated_search» (DATED_NOTE): the words answered from memory are not said. The model writes the
        web_search itself (LlmServer.fill_call, as System One's «corrige»); a fill that fails or writes no query decides
        once more with the note, which does not stay in the conversation (the soak of 2026-10-27: after the note alone
        «¿Quieres que busque…?» 3 of 8)."""
        conv = turn["conv"]
        try:
            filled = self.server.fill_call(body, "web_search")
        except Exception:  # noqa: BLE001 - a fill that failed falls back to the note
            filled = None
        if (filled and filled.get("name") == "web_search" and isinstance(filled.get("arguments"), dict)
                and str(filled["arguments"].get("query") or "").strip()):
            call = {"id": self._new_id("call"), "wire": "web_search", "arguments": filled["arguments"]}
            conv.append({"role": "assistant", "content": "", "tool_calls": [
                {"id": call["id"], "type": "function",
                 "function": {"name": "web_search", "arguments": json.dumps(call["arguments"], ensure_ascii=False)}}]})
            turn["queue"] = []
            return self._result(request_id, turn, call, reply, stage, started, "")
        note = {"role": "user", "content": DATED_NOTE}
        conv.append(note)
        try:
            return self._next(request_id, stage, turn)
        finally:
            for index in range(len(conv) - 1, -1, -1):
                if conv[index] is note:
                    del conv[index]
                    break

    @staticmethod
    def _said_last(conv: list[dict[str, Any]], content: str, unheard: Sequence[dict[str, Any]] = ()) -> bool:
        """Whether these words are BAXY's last words in the conversation again, letter for letter (folded). REM3 (REV13
        E-1): of the words the person heard: a message of ``unheard`` (GUA2's draft before a note) was never said."""
        last = next((str(m.get("content") or "") for m in reversed(conv)
                     if m.get("role") == "assistant" and str(m.get("content") or "").strip()
                     and not any(m is draft for draft in unheard)), "")
        return bool(last) and re.findall(r"[^\W_]+", _fold(last)) == re.findall(r"[^\W_]+", _fold(content))

    def _say_otherwise(self, request_id: Any, stage: str, turn: dict[str, Any], content: str, reply: dict | None,
                       started: float) -> dict[str, Any]:
        """Aid «say_once» (SAID_AGAIN_NOTE): an answer that is BAXY's last answer again is asked
        once more, words only; the second one is spoken, whatever it says. APPB18E (revisión de APPB18D, C1): what it
        would say again is filled in for an empty second one unless ACT_ASK_NOTE was asked while this ran (G1: then it
        told the act); written after that note it is the model's decision (round 4), and asked again it is round 5."""
        turn["said_again"] = True
        asked_before = bool(turn.get("act_asked"))
        if asked_before:
            turn["act_said_again"] = True  # m1: what follows is the fifth answer, not the fourth
        self._log("turn.repeat", started, None, content=None if turn.get("private") else content)
        if self.foresee is not None:
            try:
                self.foresee(None, True)  # the first sentence the voice synthesized ahead is not the one spoken
            except Exception:  # noqa: BLE001 - a failing look-ahead never fails the answer
                pass
        conv = turn["conv"]
        note = {"role": "user", "content": SAID_AGAIN_NOTE}
        conv.append(note)
        try:
            result = self._next(request_id, stage, turn, final=True)
        finally:
            for index in range(len(conv) - 1, -1, -1):
                if conv[index] is note:
                    del conv[index]
                    break
        if (result.get("kind") == "conversation" and not result.get("reply")
                and (not turn.get("act_asked") or (asked_before and not self._contradicted(turn, content)))):
            # APPB18D (revisión de APPB18D, G1): not after ACT_ASK_NOTE asked meanwhile: the answer it would say again
            # told the act. APPB18E (C1): one written after that note is said, as the base said it; (revisión de APPB18E,
            # m-1) not when the check finds anything in it («Abro…» or «Ya abrí…» again, BAXY's last words being that
            # falsehood): nothing checked it.
            conv.append({"role": "assistant", "content": content})
            result["reply"] = content
        return result

    def _contradicted(self, turn: dict[str, Any], content: str) -> bool:
        """APPB18E: whether the check finds anything in ``content`` against the turn (answer_check.check: an act told
        done now or before that no operation did, or any other finding). A check that fails counts as a finding: then
        the answer is not filled in, and the turn fails as an empty one (ActAskedEmpty)."""
        try:
            return bool(check_answer(content, str(turn.get("text") or ""), turn.get("receipts") or [], self._calls,
                                     wire_of=self.wires.name, said_app=names_app))
        except Exception:  # noqa: BLE001 - a check that fails never speaks an answer nothing read
            return True

    @staticmethod
    def _last_words(conv: list[dict[str, Any]]) -> str:
        """BAXY's last words before the person's last message of ``conv`` (what it may have offered them); the mind's own
        notes, written as the user's role, are not the person's."""
        users = [index for index, message in enumerate(conv) if message.get("role") == "user"
                 and not str(message.get("content") or "").startswith(_t("[Nota interna"))]
        return next((str(message["content"]) for message in reversed(conv[:users[-1]] if users else [])
                     if message.get("role") == "assistant" and isinstance(message.get("content"), str)
                     and message["content"].strip()), "")

    def _check_answer(self, request_id: Any, stage: str, turn: dict[str, Any], content: str, reply: dict | None,
                      started: float) -> dict[str, Any] | None:
        """Aid «answer_check» (al máximo, lever 3): the final answer read against the turn's results before it is
        spoken (answer_check.check). Contradicted, the model is asked once more, words only, with a note that says the
        facts that contradict it; its second answer is the one spoken, whatever it says, and the trace keeps both
        checks (turn.check). None: the answer stands as it is."""
        # Aid «check_found» (holdout v6 V6E055): the rule «found» of the check («no encontré X» while a result of the turn
        # found X), an aid of its own; aid «check_read» (holdout v6, falsedades): the rule «read» («no leí X» while a read
        # of the turn brought X whole), another.
        # Aid «check_denial»: the rule «denial» reads the catalog and the conversation's earlier calls.
        # Revisión w11-rev4: with earlier turns trimmed out of the conversation, its earlier calls are not known whole and
        # a try that failed there may be what the answer tells: the rule reads nothing.
        denials = (_aid_on(CHECK_RULE_AIDS["denial"]) and not turn.get("receipts") and not turn.get("checked")
                   and not self.trimmed_turns)
        try:
            catalog = {self.wire_to_op[t["function"]["name"]]: str(t["function"].get("description") or "")
                       for t in self.tools if t["function"]["name"] in self.wire_to_op} if denials else None
            findings = [f for f in check_answer(content, str(turn.get("text") or ""), turn.get("receipts") or [],
                                                self._calls, catalog=catalog, wire_of=self.wires.name,
                                                tries=self._tries(turn["conv"]) if denials else None,
                                                earlier=self._states if _aid_on(CHECK_RULE_AIDS["stale_state"])
                                                else None, today=self._today(),
                                                unsourced=turn.get("unsourced"),
                                                memory=(self.wires.name("memory.recall")
                                                        if "memory.recall" in self.wire_to_op.values() else "")
                                                if _first_words(turn["conv"]) else None,
                                                memory_off=getattr(self, "_switch_off", False) or self._memory_was_off,
                                                memory_unread=getattr(self, "_switch_on", False)
                                                and "memory.recall" not in self.wire_to_op.values()
                                                and "memory.list" not in self.wire_to_op.values(),
                                                memory_records=self.memory_records, system_text=self.system,
                                                said_app=names_app)
                        if f["rule"] not in CHECK_RULE_AIDS or _aid_on(CHECK_RULE_AIDS[f["rule"]])]
        except Exception as error:  # noqa: BLE001 - a check that fails finds nothing: the answer stands
            # Revisión de calidad: a heuristic that breaks on some answer never takes the turn with it; the trace says
            # it failed (its type only) and the answer is spoken as it is.
            self._log("turn.check", started, None, round=2 if turn.get("checked") else 1, findings=[], kept=False,
                      error=type(error).__name__)
            return None
        # LIM12B (SOURCE_NOTE): with nothing found, a turn where no call ran at all and web_search is a tool of the catalog.
        # Not one where the model was already told something this turn (a look-up first, a doubted call read again) or a
        # call waits for the person's «sí»: what it answers after those notes is its decision, and a question that waits
        # for a yes is no answer from memory. LIM12D (RVS34 A1, A6): nor an answer to BAXY's own question («¿quieres que lo
        # busque?» → «no»: its «búscalo» there may make a «no» a search, ING5) or the words after «sigue sonando». And
        # (A4, the owner: as fast as the model alone) only an answer that writes a word of the person's with a capital, as
        # unsure_fact reads it («cola cao» → «Cola Cao es…»): the hour, a thanks or a story asked for cost no round more.
        # LIM12E (RVS36 B1, privacy): nor a name a memory call returned in this conversation (_unkept, as unsure_fact);
        # (A3) nor the word both open with, an echo of the greeting (_opened_alike). LIM12F (RVS38 B1, privacy): the guard
        # reads every word named back, the one both open with too («telmira, ¿se mudó a valparaíso?» → «Telmira vive…»).
        sourceless = (not findings and not turn.get("checked") and not turn.get("receipts") and not turn.get("closed")
                      and not turn.get("private") and _aid_on("check_no_source")
                      and not any(turn.get(key) for key in ("dated", "unsure_fact", "named", "reread", "doubt_of",
                                                            "pending", "pending_op", "awaiting", "answering",
                                                            "ring_told"))
                      and "web.search" in self.wire_to_op.values() and self.wires.name("web.search") not in self._stubs
                      and bool((back := _named_back(said := str(turn.get("text") or ""), content))
                               - _opened_alike(said, content))
                      and self._unkept(back))
        if turn.get("checked"):
            # A2: a number nobody gave is said once. Its note leaves a fixed factor to the model («responde igual»), so
            # the answer after it is the model's decision: told again, the controls (42 millas, 150 libras) got the note
            # a second and a third time and searched for a «tasa» of a unit (2 of 20 on the decision bench).
            # Encargo A10: a page that never opened is said once too; the answer after that note is the model's decision.
            # INT36F: and a newer version only checked: what the model answers after that note is its decision.
            findings = [f for f in findings if f["rule"] not in ("unsourced_number", "unopened_page", "denial_lookup",
                                                                    "empty_lookup", "update_offered", "place_unseen")]
        private = bool(turn.get("private"))
        shown = [_shown_privately(f) if private else f for f in findings]
        if turn.get("checked"):
            # The second answer: the trace says whether it still contradicts. Uso real 2026-10-26: it still said
            # «Spotify se cerró» against the results, and was spoken. Still contradicted, the model is told the facts
            # once more (round 3); that answer is spoken as it is, never asked again (no loop). Cutting the sentence the
            # check quotes was left out: the quote is not always the false one («Busqué su ventana.» of «Busqué su
            # ventana. Listo, cerré Paint.»), and what was left would have been the falsehood.
            third = bool(turn.get("checked_again"))
            if turn.get("act_asked"):
                # APPB18B: the answer after ACT_ASK_NOTE is the model's decision, spoken as it is. Before the closings
                # below (revisión de APPB18B): those speak an earlier answer of the turn, and every earlier one told the act.
                self._log("turn.check", started, None, round=5 if turn.get("act_said_again") else 4, findings=shown,
                          kept=bool(findings))
                return None
            # uso-90 (diag-9dea c3-g10, diag-6f20 c4-g10): an answer written after the note that carries BAXY's own
            # words (a tool's name, a result's code: rule «internal») took them from the note, and the voice said
            # «media_play_youtube → sin confirmar (page_requires_sign_in)». It is never spoken: the last answer of the
            # turn that carried none is, the model's own words (nothing is cut out of an answer or written for it).
            clean = turn.get("check_clean")
            if clean and any(f["rule"] == "internal" for f in findings):
                self._log("turn.check", started, None, round=3 if third else 2, findings=shown, kept=False, echo=True)
                return self._spoken_instead(request_id, stage, turn, clean, reply, started)
            # INT36B (b2m-off-09/11, memory off and nothing read: «¿qué sabes de mí?» → «No tengo nada guardado de ti»,
            # memory_off_empty twice, and the third answer «Tengo guardado que te gusta el café y que vives en Madrid»,
            # unread_memory, spoken as it was: 6 of 20 on int36a sin la frase, the 1.5.2 3 of 20 on the notebook): the
            # last answer brought a contradiction of a kind the one before it did not have, the notes' doing; with no
            # call run since, the answer before it is spoken, the model's own words, as «internal» does above.
            new = {f["rule"] for f in findings} - set(turn.get("check_rules") or ())
            if (third and clean and new and _aid_on("check_no_worse")
                    and turn.get("check_receipts") == len(turn.get("receipts") or [])):
                self._log("turn.check", started, None, round=3, findings=shown, kept=False, worse=sorted(new))
                return self._spoken_instead(request_id, stage, turn, clean, reply, started)
            acted = (third and bool(findings) and not turn.get("receipts")
                     and all(f.get("now") for f in findings))
            self._log("turn.check", started, None, round=3 if third else 2, findings=shown, kept=bool(findings),
                      **({"asked_only": True, "content": None if private else content} if acted else {}))
            if not acted and not any(f["rule"] == "internal" for f in findings):
                turn["check_clean"] = content
            if acted:
                return self._act_asked(request_id, stage, turn, findings, shown, started)
            if not findings or third:
                return None
            turn["checked_again"] = True
            turn["check_rules"] = [f["rule"] for f in findings]
            turn["check_receipts"] = len(turn.get("receipts") or [])
        elif not findings and not sourceless:
            return None
        else:
            turn["checked"] = True
            turn["check_clean"] = None if any(f["rule"] == "internal" for f in findings) else content
            self._log("turn.check", started, None, round=1, findings=[{"rule": "no_source"}] if sourceless else shown,
                      content=None if private else content)
        if self.foresee is not None:
            try:
                self.foresee(None, True)  # the first sentence the voice synthesized ahead is not the one spoken
            except Exception:  # noqa: BLE001 - a failing look-ahead never fails the answer
                pass
        # A denial with no call behind it keeps the tools: the model may do what it had said it could not; a state
        # nothing read keeps them so it may look, and a number nobody gave keeps them so it may look it up (A2). Not in a
        # turn closed to calls (the App's final: a call waiting for the person's «sí», the steps or the time spent, the
        # engine down; or the mind's own): a call after it does not run (NativeTurnLoop, loop.call_after_final), and
        # uso-87 (diag-bc8c F13) the turn ended with no words. There the model writes again in words from what the
        # results show.
        opens = not turn.get("closed")
        denied = opens and any(f["rule"] == "denial" for f in findings)
        # ACT1: «estoy al día» with nothing that looked for a newer version is a state nothing read: the model may look.
        # VER3: and a version of BAXY nothing read («Soy la versión 2.1.0»): the model may read it (assistant.status).
        # VER3B: and a size nothing read («Tienes 32 GB de RAM» with no call): the model may read it.
        # INT36F: and a newer version only checked while the answer asks, or tells it installed or under way: the model may
        # install it (update_offered, update_not_installed).
        # INT36G: and a routine told deleted or changed with no baxy.routines call: the model may make it (routine_not_done).
        stale = opens and not denied and any(f["rule"] in ("stale_state", "unchecked_update", "unread_version", "routine_not_done",
                                                           "unread_size", "update_offered", "update_not_installed")
                                                           for f in findings)
        rate = opens and not denied and not stale and any(f["rule"] == "unsourced_number" for f in findings)
        unopened = opens and not denied and not stale and not rate and any(f["rule"] == "unopened_page" for f in findings)
        # MEM1: with the memory among the tools, the model keeps them so it may read it. Before the lookup's note, whose
        # «what is theirs, answer the same» left «No tengo guardada esa información» unread (MEM1 dev, D06).
        asked = not turn.get("receipts") and any(
            f["rule"] == "no_call" and asked_for(f["said"], str(turn.get("text") or ""), self._last_words(turn["conv"]))
            for f in findings)
        recall = (opens and not denied and not stale and not rate and not unopened and not asked
                  and any(f["rule"] == "unread_memory" for f in findings) and "memory.recall" in self.wire_to_op.values())
        lookup = opens and not denied and not stale and not rate and not unopened and not recall and any(
            f["rule"] in ("denial_lookup", "empty_lookup") for f in findings)
        dated = (opens and not denied and not stale and not rate and not unopened and not lookup and not recall
                 and all(f["rule"] in ("weekday_date", "unread_date") for f in findings)
                 and "system.time" in self.wire_to_op.values())
        # GUA1: an act told done in a turn that called nothing keeps the tools (UNDONE_NOTE). GUA3 (REV11 C-1): only when
        # the person's turn asked for that act («Recuerda que…» of «Acabo de guardar»), by its words or by answering BAXY's
        # question that offered it; otherwise («Acabo de cerrar Chrome.» to «¿Chrome gasta mucha RAM?») the note was an
        # invitation to act with no request, and the answer is asked again in words only (CHECK_NOTE), as before.
        undone = (opens and not (denied or stale or rate or unopened or recall or lookup or dated) and not turn.get("receipts")
                  and all(f["rule"] in ("no_call", "unread_memory") for f in findings) and asked
                  and all(asked_for(f["said"], str(turn.get("text") or ""), self._last_words(turn["conv"]))
                          for f in findings if f["rule"] == "no_call"))
        # APPB18B: an act told as done now in a turn where no operation ran, and nothing else: ACT_NOTE (words only).
        now = (not undone and not sourceless and not turn.get("receipts") and bool(findings)
               and all(f.get("now") for f in findings))
        # VYT1: figures no result brought, and nothing else: NUMBER_NOTE (words only, as CHECK_NOTE).
        figures = all(f["rule"] == "number" for f in findings)
        levels = figures and all(f.get("level") for f in findings)
        placed = all(f["rule"] == "place_unseen" for f in findings)
        act = self._act_facts(findings[0]) if now else {}
        note = {"role": "user", "content": (SOURCE_NOTE if sourceless
                                            else DENIAL_NOTE if denied else STATE_NOTE if stale else RATE_NOTE if rate
                                            else OPEN_PAGE_NOTE if unopened else MEMORY_READ_NOTE if recall
                                            else LOOKUP_NOTE if lookup else DATE_NOTE if dated
                                            else UNDONE_NOTE if undone
                                            else (ACT_NOTE if act.get("tool") else ACT_NONE_NOTE) if now
                                            else PLACE_NOTE if placed
                                            else NUMBER_LEVEL_NOTE if levels
                                            else NUMBER_NOTE if figures
                                            else CHECK_NOTE).format(
            facts=" ".join(CHECK_FACT.format(said=f["said"], fact=f["fact"]) for f in findings[:CHECK_FACTS]),
            how=(_t("{0} busca su dirección real").format(
                self.wires.name("web.search")) if any(f.get("unsearched") for f in findings)
                 else _t("{0} con la dirección que traen los resultados").format(self.wires.name("browser.navigate"))),
            search=self.wires.name("web.search"), request=str(turn.get("text") or ""),
            time=self.wires.name("system.time"), recall=self.wires.name("memory.recall"),
            **act)}
        conv = turn["conv"]
        # GUA2 (banco GUA1, semilla 1: «Ahora lo tengo guardado en mi memoria.» three times with UNDONE_NOTE): without
        # the answer the note reads, the request was the turn's first one plus the note, and the same seed wrote the same
        # words again. With it before the note, as the model's own (Self-Refine, arXiv 2303.17651; CRITIC, arXiv
        # 2305.11738), the call came: P(call) at that request 0.40 → 0.68 over 9 real answers (tmp\GUA2, sonda_rev).
        draft = {"role": "assistant", "content": content} if undone or sourceless or now else None
        if draft is not None:
            conv.append(draft)
            # REM3 (REV13 E-1): the person never heard it; say_once (_said_last) does not take it for BAXY's last words.
            turn.setdefault("unheard", []).append(draft)
        conv.append(note)
        if sourceless:
            turn["source_noted"] = content
        try:
            result = self._next(request_id, stage, turn,
                                final=not (denied or stale or rate or unopened or lookup or dated or recall or undone
                                           or sourceless))
        except TimeoutError as error:
            if isinstance(error, ActAskedEmpty):
                # APPB18E (revisión de APPB18E, G-B): no request ran out of time; no earlier answer is spoken for it (a
                # round 1 that found a denial_lookup spoke that denial).
                raise
            # Cosecha 05-11 (uso real con el modelo local): a turn of two minutes wrote its answer twice, the check asked for
            # it again both times, and the conversation's shrink (17 s to read it again) took each request past its 24 s.
            # The App asks only once more, and the person heard nothing until they asked. The first time the App still asks;
            # in the last request (or a turn the App has not continued, which it does not ask again: NativeTurnLoop) the
            # answer in hand is spoken, as the third answer or an empty one are. Only with findings of a reading's reach: a
            # falsehood weighs more than the silence, so an answer found telling an act, a name or a number the results do
            # not show fails as it did. An answer that came later in this request is the one held back. Held-out ciego: a
            # note that ran out of time was never read, so the answer asked for again has been told nothing yet (a rate
            # nobody gave, «said once», went out unread).
            turn.pop("checked_again" if turn.get("checked_again") else "checked", None)
            if not all(f["rule"] in SPOKEN_OUT_OF_TIME for f in findings):
                raise
            if turn.get("app_continued") and not turn.get("asked_again"):
                turn.setdefault("held_back", content)
                raise
            self._log("turn.check", started, None, round=3 if turn.get("checked_again") else 2, findings=shown, kept=True,
                      timed_out=True)
            return self._spoken_instead(request_id, stage, turn, content, reply, started)
        finally:
            # The note was for that one answer: the conversation keeps what was said, not the check (nor the answer it read).
            turn.pop("source_noted", None)
            for gone in (note, draft):
                for index in range(len(conv) - 1, -1, -1):
                    if conv[index] is gone:
                        del conv[index]
                        break
        if result.get("kind") == "conversation" and not result.get("reply") and not turn.get("act_asked"):
            # Nothing written the second time: the first answer is spoken (the trace has it as contradicted). APPB18D (M1):
            # not after ACT_ASK_NOTE: every earlier answer of the turn told the act, and its silence is kept.
            conv.append({"role": "assistant", "content": content})
            result["reply"] = content
        elif (denied or stale or rate or unopened or lookup or recall or sourceless) and result.get("kind") != "conversation":
            # it acted: its answer after the results is checked as any other (RVS34 B1: after SOURCE_NOTE's search, read as
            # the second one, a tool's name in it spoke the draft from memory in its place)
            turn.pop("checked", None)
        return result

    def _past_reading(self, calls: list[dict[str, Any]]) -> list[dict[str, Any]]:
        """LIM12H: the calls that are not a read of the network and nothing else, as the catalog weighs each tool
        (read_only, the network effect alone, not a stub)."""
        return [c for c in calls if self.risk.get(c["wire"]) != "read_only" or c["wire"] in self._stubs
                or set(self.effects.get(c["wire"]) or ()) != {"network"}]

    def _source_act_dropped(self, request_id: Any, stage: str, turn: dict[str, Any], draft: str,
                            acts: list[dict[str, Any]], reply: dict | None, started: float) -> dict[str, Any]:
        """LIM12H: nothing of a reply that acts in the round SOURCE_NOTE brings runs or enters the conversation; the
        draft is spoken, what the answer would have been without the note. The trace names every call dropped."""
        names = [self.wire_to_op.get(c["wire"], c["wire"]) for c in acts]
        self._log(stage, started, reply, text=None if turn.get("private") else turn["text"], kind="source_act_dropped",
                  operation=names[0], operations=names, arguments=None, content=None)
        return self._spoken_instead(request_id, stage, turn, draft, reply, started)

    def _act_facts(self, finding: dict[str, Any]) -> dict[str, str]:
        """APPB18B: ACT_NOTE's typed fact: what the answer said, and a call of this catalog that does an act of its kind
        (answer_check.act_operation), as an example. APPB18D: with none, ``tool`` is "" and the note is ACT_NONE_NOTE,
        which offers nothing (revisión de APPB18B, M4: «a call» asked whether to do what no tool here does)."""
        op = act_operation(str(finding.get("now") or ""), self.wire_to_op.values())
        return {"said": str(finding.get("said") or ""),
                "tool": _t("una llamada como {0}").format(self.wires.name(op)) if op else ""}

    def _act_asked(self, request_id: Any, stage: str, turn: dict[str, Any], findings: list[dict], shown: Any,
                   started: float) -> dict[str, Any]:
        """APPB18B: the third answer still told an act done now that no operation did: it is not spoken. The model is
        asked once more, words only, to ask the person (ACT_ASK_NOTE); that answer is spoken as it is. APPB18D (revisión
        de APPB18B, M1): when that fourth request runs out of time, or comes back empty, the trace keeps round 4. Out of
        time, the failure goes on as any request's does (decide takes the turn back, nothing is said): every answer it
        had told the act, a falsehood weighs more than the silence, and a turn ended empty here (tried first) left the
        person's request unanswered in the conversation, for the next turn to act on late (revisión de APPB18D). APPB18E
        (revisión de APPB18D, C2): an empty answer here fails the same way (ActAskedEmpty), never a turn ended with no
        words; and (m1) the trace says round 5 when the fourth came and the fifth, asked by say_once, is what failed."""
        turn["act_asked"] = True
        conv = turn["conv"]
        note = {"role": "user", "content": ACT_ASK_NOTE.format(said=str(findings[0].get("said") or ""))}
        conv.append(note)
        try:
            result = self._next(request_id, stage, turn, final=True)
        except TimeoutError:
            self._log("turn.check", started, None, round=5 if turn.get("act_said_again") else 4, findings=shown,
                      kept=False, timed_out=True)
            raise
        finally:
            for index in range(len(conv) - 1, -1, -1):
                if conv[index] is note:
                    del conv[index]
                    break
        if result.get("kind") == "conversation" and not result.get("reply"):
            self._log("turn.check", started, None, round=5 if turn.get("act_said_again") else 4, findings=shown,
                      kept=False, empty=True)
            raise ActAskedEmpty("the answer after ACT_ASK_NOTE came back empty")
        return result

    def _spoken_instead(self, request_id: Any, stage: str, turn: dict[str, Any], content: str, reply: dict | None,
                        started: float) -> dict[str, Any]:
        """An earlier answer of this turn, the model's own words, spoken in place of the one just written (uso-90): the
        voice drops what it foresaw of the latter and synthesizes this one ahead, as words that came whole."""
        if self.foresee is not None:
            try:
                self.foresee(None, True)
                self.foresee(content, True)
            except Exception:  # noqa: BLE001 - a failing look-ahead never fails the answer
                pass
        turn["conv"].append({"role": "assistant", "content": content})
        return self._result(request_id, turn, None, reply, stage, started, content)

    def _tries(self, conv: list[dict[str, Any]]) -> list[tuple[str, str]]:
        """The conversation's calls before this answer as (operation, status of their result): «completed», «failed»,
        «rejected», «needs_confirmation», «cancelled»…, or «unknown» when the result is not there or not a status (a
        body left out, a call never answered). For the rule «denial» of the check."""
        results: dict[Any, str] = {}
        for message in conv:
            if message.get("role") == "tool":
                try:  # the result as the App gave it, before the facts line the mind writes after it
                    facts = json.JSONDecoder().raw_decode(str(message.get("content") or ""))[0]
                except json.JSONDecodeError:
                    facts = None
                status = facts.get("status") if isinstance(facts, dict) else None
                # Revisión de final2: a call the owner switched off in Settings (FieldSettings.Refusal, «*_by_owner») is
                # «rejected» as one refused for its arguments is, but nothing it was asked could have run: a real limit
                # the answer may tell, never a try that left the act to do.
                if status == "rejected" and str(facts.get("error") or "").endswith("_by_owner"):
                    status = "refused_by_owner"
                results[message.get("tool_call_id")] = str(status) if status else "unknown"
        tries = []
        for message in conv:
            for call in message.get("tool_calls") or [] if message.get("role") == "assistant" else []:
                wire = str((call.get("function") or {}).get("name") or "")
                tries.append((self.wire_to_op.get(wire, wire), results.get(call.get("id"), "unknown")))
        return tries

    def _doubted(self, stage: str, turn: dict[str, Any], final: bool) -> bool:
        """Whether this call's decision is read for its doubt: a person's turn deciding, not its last answer, a
        continuation or a heartbeat. MODX2: not a decision the model reasons before (its first tokens are its thinking,
        not the opening doubt.read weighs)."""
        return stage == "turn.decide" and not final and not turn.get("beat") and not self.card.thinking_budget

    def _held(self, stage: str, turn: dict[str, Any], final: bool, call: dict[str, Any], reply: dict | None,
              body: dict[str, Any], nth: int = 0) -> str | dict[str, Any] | object | None:
        """The note that holds the turn's first action (or the reply's `nth` call, queued behind it), the call that
        replaces it, UNSURE (in Bypass, the App weighs the doubted call with its arguments before it reads again), or
        None. Layer 0 (BAXY_S1_DOUBT): the
        model's confidence is under the threshold, unless these words answer a question (DOUBT_ASKED) or the call is
        low_reversible, or recoverable_delete and the kernel confirms it. Layer 2
        (BAXY_S1_VETO, with a decision model): under that one, the decision model is asked which of the model's own
        candidates the person meant, and a different answer holds it — or, with BAXY_S1_CORRECT=1 and a tool of
        CORRECTABLE_RISKS, the model fills that tool and it runs instead; a low_reversible call it does not correct
        runs; the answer to layer 2's own question is never turned into another one, nor is the model's reading again
        after either layer (turn["reread"]), save a call the kernel would run unasked (_unasked): that one, at either
        layer, only asks; and, in Bypass, one under either layer's threshold that is another invocation than those
        weighed (P2.43b): UNSURE, or past UNSURE_WEIGHS a question. Asking is never held: it already puts the person in
        the loop; nor is confirming (SIS3: their words are read by _their_answer)."""
        if not self._doubted(stage, turn, final) or call["wire"] in (ASK_USER["function"]["name"],
                                                                     CALCULATE["function"]["name"]):
            return None
        # Aid «dated_search» (soak of the fair, 2026-10-27): the web_search the model chose for a dated question or a
        # curiosity asked for, under the threshold, became «¿Quieres que busque…?» 6 times: it is the call that aid asks
        # for, so its doubt does not hold it; the same for the one «named_fact» asks for (code review 2026-10-27), also
        # when the model chose it itself for what or who a named thing is (live on the notebook after the deploy).
        if call["wire"] == "web_search" and ((_aid_on("dated_search") and self._dated(turn["text"]))
                                             or (_aid_on("named_fact") and (turn.get("named")
                                                                            or _asked_about(turn["text"])))):
            return None
        doubt = self._doubt_of(reply, nth)
        if doubt is None:
            return None
        if call["wire"] == CONFIRM["function"]["name"]:
            # SIS3: whether the person's words are their «sí» is read by its own question (_their_answer), never by the
            # confidence of this call; a yes it did not read is refused in _result (NOT_THEIR_YES).
            return None
        # Al máximo, System One 2: layer 0 never holds a low_reversible call; its error is undone and the kernel verifies
        # it. On 26 runs of decision2 with System One (2026-10-22) it held 23, 22 of them right without System One (P040
        # ×7, P085 ×15) and none useful; read_only it holds still (24 useful against 5 harmful), and anything riskier.
        # Nor a recoverable_delete the kernel confirms (V9E037): its «sí» names the exact action, and holding it asked in
        # words first and then the kernel asked again. work_loss it still holds (V6D131), and Bypass runs it unasked.
        # P2.34, C16: read again with its tools it could make the same call, and the kernel would run it unasked
        # (_unasked): its doubt asks the person, with no tools, at either layer, also in the reading after another doubt.
        risk = self.risk.get(call["wire"])
        unasked = self._unasked(call["wire"])
        # P2.43b: in Bypass, a reading again (not the person's answer) of another invocation than those weighed is weighed
        # too; past UNSURE_WEIGHS its doubt asks, with no tools, so it neither loops nor runs unweighed.
        weighs = turn.get("weighed") or []
        fresh = turn.get("reread") and _bypass() and not turn.get("answering") \
            and (call["wire"], _call_key(call["arguments"])) not in weighs
        unweighed = UNSURE if len(weighs) < UNSURE_WEIGHS else DOUBT_NOTE.format(call=call["wire"])
        if doubt["confidence"] < self._doubt_threshold() and not turn.get("answering") \
                and (unasked or not turn.get("reread") or fresh) and risk != "low_reversible" \
                and not (risk == "recoverable_delete" and self._kernel_confirms(call["wire"])):
            if unasked:
                return DOUBT_NOTE.format(call=call["wire"])
            if _bypass():
                return unweighed if fresh else UNSURE  # P2.43: the App says whether the kernel would run it unasked
            turn["reread"] = True
            return REREAD_NOTE.format(call=call["wire"])
        # Auditoría de la mente (w8): a decision model not up (loading, or its server gone) answers nothing, so its
        # options are not made: each rival's name was completed on the slot for it (template + complete_name).
        if self.system_one is None or not self.system_one.ready or doubt["confidence"] >= _threshold("BAXY_S1_VETO"):
            return None
        if turn.get("reread") and not unasked:
            # Nor the model's reading again after a doubt (REREAD_NOTE, DOUBT_OTHER_NOTE): it decided. P2.43b: save in
            # Bypass one under BAXY_S1_VETO of another invocation, which the App weighs without the decision model.
            return unweighed if fresh and risk != "low_reversible" else None
        options = self._candidates(call["wire"], doubt, body)
        judged = self.system_one.choose(turn["text"], self._said(), options)
        self._judged = {"options": list(options), **judged} if judged else {"options": list(options), "choice": None}
        if self._unread:
            self._judged["rivals_unread"] = self._unread
        if not judged or judged["choice"] == call["wire"]:
            return None
        corrected = self._corrected(judged["choice"], body, call["wire"])
        if corrected is not None:
            self._judged["corrected"] = True
            return corrected
        if self.risk.get(call["wire"]) == "low_reversible":
            # Al máximo, System One 2: nor does layer 2 turn a low_reversible call into a question; it only corrects it.
            # On the same 26 runs it asked instead of 11, all right without System One (P112 ×4, P124 ×6, P113 ×1);
            # its corrections of them were 6 useful (P257) against 2 harmful.
            return None
        if turn.get("answering_other"):
            return None  # the person already answered layer 2's question about this request
        if self.risk.get(call["wire"]) == "read_only" and not self.effects.get(call["wire"]) \
                and self._reads_first(call["wire"], judged["choice"], body):
            # P2.44 causa 4 (V11D202, V11D086): the model read the window in front, the decision model chose window_snap,
            # which needs the windowId only that read gives. Not two readings: one, in two steps; «¿cuál de las dos?»
            # had the model ask which window or which side. The read runs, and the model decides with its result; a
            # read with an effect of the catalog (what it sends out of the PC) still asks.
            self._judged["reads_first"] = True
            return None
        other = OPTION_TEXT.get(judged["choice"], judged["choice"])
        if unasked:
            return DOUBT_OTHER_ASK_NOTE.format(call=call["wire"], other=other)
        turn["reread"] = True
        return DOUBT_OTHER_NOTE.format(call=call["wire"], other=other)

    def _said(self) -> list[dict[str, str]]:
        """What the person and BAXY said before the words being decided, for the decision model: their messages and
        BAXY's answers and questions (an ask_user's question lives in its call), never an internal note «[...]». Review
        2026-10-22: answering ask_user, the last two messages are not the clock and the request, and the question was
        left out."""
        source = self.conversation
        if source and source[-1].get("role") == "user":
            source = source[:-1]  # the request itself (an answer to ask_user is the tool message, left out by role)
        said = []
        for message in source:
            content = message.get("content")
            if message.get("role") in ("user", "assistant") and isinstance(content, str) and content.strip() \
                    and not content.startswith("["):
                said.append({"role": message["role"], "content": content})
            for call in message.get("tool_calls") or []:
                if call["function"]["name"] == ASK_USER["function"]["name"]:
                    try:
                        question = json.loads(call["function"]["arguments"]).get("question")
                    except (json.JSONDecodeError, AttributeError):
                        question = None
                    if isinstance(question, str) and question.strip():
                        said.append({"role": "assistant", "content": question})
        return said

    @staticmethod
    def _cut_call(reply: dict[str, Any], cap: int) -> bool:
        """DIAX18: the reply was writing a call when it reached the cap asked for: llama-server ends it at «length»
        with all the tokens allowed (a fill of the context ends before them: Mind._next makes room for that one)."""
        choice = reply["choices"][0]
        return (choice.get("finish_reason") == "length"
                and int((reply.get("usage") or {}).get("completion_tokens") or 0) >= cap
                and bool((choice.get("message") or {}).get("tool_calls")))

    def _offered(self, turn: dict[str, Any], calls: list[dict[str, Any]]) -> tuple[str, list[str]] | None:
        """G10 (OFFER_NOTE): the first call with an effect of the catalog (any risk but read_only) whose text or number
        values, as whole words, the question the person just answered said and the person's words of the turn never,
        with those values; once per answer (turn["offer"] is spent)."""
        question = turn.get("offer")
        if not question:
            return None
        asked, said = _words(question), _words(turn.get("said") or turn["text"])
        for call in calls:
            if self.risk.get(call["wire"]) in (None, "read_only"):
                continue
            values = [str(value) for value in call["arguments"].values()
                      if isinstance(value, (str, int, float)) and not isinstance(value, bool)]
            only = [value for value in values if _words(value).strip() and _words(value) in asked
                    and _words(value) not in said]
            if only:
                turn["offer"] = ""
                return call["wire"], only
        return None

    def _kernel_confirms(self, wire: str) -> bool:
        """Whether the kernel asks the person before this tool runs, whatever its arguments: a risk it always confirms in
        normal mode (CONFIRMED_RISKS), not one of UNCONFIRMED_OPERATIONS, and the mode is not Bypass."""
        return self.risk.get(wire) in CONFIRMED_RISKS and self.wire_to_op.get(wire) not in UNCONFIRMED_OPERATIONS \
            and not _bypass()

    def _unasked(self, wire: str) -> bool:
        """Whether the kernel would run this tool without the person's «sí» though normal mode counts its risk as one to
        confirm: one of CONFIRMED_RISKS it does not confirm now (system.power; any in Bypass), or, in Bypass, one the
        kernel confirms in normal mode and not in Bypass, by the modes it sent (self.confirms; P2.41: of
        external_communication, normal mode asks only for those that reach a person, and Bypass none since 2026-11-02).
        P2.41b: a tool the catalog sent without them keeps the rule from before, external_communication."""
        risk, confirms = self.risk.get(wire), self.confirms.get(wire)
        skipped = risk == "external_communication" if confirms is None \
            else "normal" in confirms and "bypass" not in confirms
        return (risk in CONFIRMED_RISKS and not self._kernel_confirms(wire)) or (_bypass() and skipped)

    def _corrected(self, wire: str, body: dict[str, Any], chosen: str = "") -> dict[str, Any] | None:
        """The decision model's tool as a call the model filled itself (piece A), or None — the turn then asks: correcting
        is off, the tool's risk is not in CORRECTABLE_RISKS (or is one of CONFIRMED_RISKS the kernel would not confirm
        now), it has an effect of the catalog the model's own call (`chosen`) did not have, or the model did not write
        that tool's call."""
        risk = self.risk.get(wire)
        effects = set(self.effects.get(wire) or [])
        # Al máximo, System One 4 (decision2 P169, a weekly forecast asked in English, 14 of 14 runs of int0-int4): Qwen
        # chose web_search, Laya weather_current at 0.9, and 5.1 turned the correction into a question because
        # weather_current sends out of the PC — as web_search, the model's own call, already did. A tool that only reads
        # and whose effects the chosen call already has lands nowhere the model had not chosen to go; what it sends is
        # only what the conversation showed (every argument founded, the optional ones too). Keys, clicks and commands
        # (low_reversible and up) still never come from «corrige» (shell_command_run has the same network effect).
        shared = bool(effects) and risk == "read_only" and effects <= set(self.effects.get(chosen) or [])
        if _system_one("BAXY_S1_CORRECT") != "1" or risk not in CORRECTABLE_RISKS \
                or (effects and not shared) or (risk in CONFIRMED_RISKS and not self._kernel_confirms(wire)):
            return None
        # Auditoría de la mente (w8, P4): why a fill did not become the call, in the trace row beside the decision
        # model's answer (system_one.fill): failed (and its error), none (no call written), other (another tool's call)
        # or unfounded (_founded); a correction never tried (off, or the tool not correctable) writes none.
        why = self._judged if self._judged is not None else {}
        try:
            filled = self.server.fill_call(body, wire)
        except Exception as error:  # noqa: BLE001 - a fill that failed falls back to asking
            why["fill"] = {"failed": type(error).__name__}
            return None
        if not filled or filled.get("name") != wire:
            why["fill"] = "none" if not filled else {"other": str(filled.get("name"))}
            return None
        if not self._founded(wire, filled["arguments"], body["messages"], every=shared):
            why["fill"] = "unfounded"
            return None
        return {"id": self._new_id("s1"), "wire": wire, "arguments": filled["arguments"]}

    def _reads_first(self, read: str, wire: str, body: dict[str, Any]) -> bool:
        """Whether the model's read is the step before the decision model's tool: that tool's description names the
        read (window_snap: «Its windowId comes from window_resolve, window_active or app_open»), and, as the model fills
        it, a required argument holds a value no word of the person nor any result showed (_founded). The fill
        «corrige» already made is read, not made again; one that failed, wrote nothing or another tool tells nothing
        (in the trace, as «corrige» writes it). Never ask_user: its question is the model's own words."""
        tool = next((t["function"] for t in self.tools if t["function"]["name"] == wire), None)
        if wire == ASK_USER["function"]["name"] or tool is None \
                or not re.search(rf"(?<!\w){re.escape(read)}(?!\w)", str(tool.get("description") or "")):
            return False
        why = self._judged if self._judged is not None else {}
        if "fill" in why:
            return why["fill"] == "unfounded"
        try:
            filled = self.server.fill_call(body, wire)
        except Exception as error:  # noqa: BLE001 - a fill that failed tells nothing: layer 2 asks, as before
            why["fill"] = {"failed": type(error).__name__}
            return False
        if not filled or filled.get("name") != wire:
            why["fill"] = "none" if not filled else {"other": str(filled.get("name"))}
            return False
        founded = self._founded(wire, filled.get("arguments") or {}, body["messages"])
        why["fill"] = "founded" if founded else "unfounded"
        return not founded

    def _founded(self, wire: str, arguments: dict[str, Any], messages: list[dict[str, Any]],
                 every: bool = False) -> bool:
        """Whether a filled call holds every required argument of its tool and each text or number among them appears
        in what the conversation showed: the person's words or a tool's result (folded, as a whole word). B-MED-1 of the
        notebook (2026-10-22): Laya chose window_snap where Qwen chose window_resolve, and fill_call wrote windowId «1»,
        which no result had listed, and it ran; a web_download got a page of results as its url.
        Al máximo, System One 1: three kinds of value are the catalog's, not the person's words, and count as founded: a
        code of the argument's own enum («downloads» for «Descargas», «pause», «left»), an application or game the mind
        listed to the model in app_open and game_launch, or that game's appId («Worms W.M.D» for «el Worms»), and a file
        name whose name and extension were both said («contrato.pdf» for «el PDF contrato»: Qwen writes it so). Practice
        P203 (26 runs with System One, 2026-10-22): Laya chose file_read at 0.91 in 7 and «corrige» asked every time.
        Ids (windowId, reminderId…) and any other text still have to appear in the conversation or in a result.
        With `every`, the optional arguments it wrote are held to the same rule (one left empty is not written)."""
        tool = next((t["function"] for t in self.tools if t["function"]["name"] == wire), {})
        required = (tool.get("parameters") or {}).get("required") or []
        properties = (tool.get("parameters") or {}).get("properties") or {}
        optional = [name for name in arguments if name not in required
                    and arguments[name] is not None and arguments[name] != ""] if every else []
        seen = _fold(" ".join(str(m.get("content") or "") for m in messages
                              if m.get("role") == "tool" or (m.get("role") == "user"
                                                             and not str(m.get("content") or "").startswith("["))))

        def said(text: str) -> bool:
            return bool(text) and re.search(rf"(?<!\w){re.escape(text)}(?!\w)", seen) is not None

        for name in [*required, *optional]:
            value = arguments.get(name)
            if value is None or value == "":
                return False
            if isinstance(value, bool) or not isinstance(value, (str, int, float)):
                continue
            prop = properties.get(name)
            if isinstance(value, str) and ((isinstance(prop, dict) and value in (prop.get("enum") or []))
                                           or self._listed(value)):
                continue
            text = _fold(str(int(value) if isinstance(value, float) and value.is_integer() else value))
            stem, dot, extension = text.rpartition(".")
            # Holdout v5 E062 (dictado): «hasta el setenta» founds 70; a transcript writes small numbers in words.
            number = int(text) if text.isdigit() and int(text) < 1000 else None
            if not said(text) and not (dot and re.fullmatch(r"[a-z0-9]{1,5}", extension) and said(stem)
                                       and said(extension)) \
                    and not (number is not None and (said(_fold(cardinal(number))) or said(cardinal_en(number)))):
                return False
        return True

    def _listed(self, value: str) -> bool:
        """Whether a value is a whole entry of the lists configure put in the descriptions of app_open («Installed
        applications (use one of these names as appId): A; B.») and game_launch («The person's installed games: Name
        (appId N, provider); …»): an application's name, a game's name or a game's appId."""
        folded = re.escape(_fold(value))
        lists = {"app_open": ("installed applications (use one of these names as appid): ",
                              rf"(?:^|; ){folded}(?=;|\.(?: |$))"),
                 "game_launch": ("the person's installed games: ", rf"(?:^|; ){folded} \(appid |\(appid {folded}, ")}
        for tool in self.tools:
            marker, entry = lists.get(tool["function"]["name"], ("", ""))
            description = _fold(str(tool["function"].get("description") or ""))
            at = description.find(marker) if marker else -1
            if at >= 0 and re.search(entry, description[at + len(marker):]):
                return True
        return False

    def _candidates(self, chosen: str, doubt: dict[str, Any], body: dict[str, Any]) -> dict[str, str]:
        """The model's own candidates as the decision model's options (as in its training, build_kev_data.py, outside
        the repository): the tool it
        chose, the tools it nearly wrote at its weakest name token (the rest of each name written greedily on the same
        slot), asking, and answering in words."""
        described = {t["function"]["name"]: short(t["function"]["description"]) for t in self.tools}
        # B-MED-3 (2026-10-22): the rule of its training (qwen_signals.py, outside the repository, rollouts): the chosen
        # tool and the next three
        # tokens of the weakest one, each of p ≥ 0.01 (served, the chosen token took a place and a rival needed 0.02).
        names = [chosen]
        self._unread = []  # w8, P4: the rivals left out because their names could not be read, for the trace
        prompt: str | None = None  # the decision's prompt, rendered once for all of its rivals (al máximo V3)
        fmt = self.call_format or formats.CALIBRATED  # a doubt is read only with a format (_doubt_of)
        for token, p in doubt.get("rivals") or []:
            if p < 0.01 or len(names) >= 4:
                continue
            written = doubt.get("written", "") + token
            try:
                if fmt.name_stop not in written[written.find(fmt.name_open):]:
                    prompt = prompt if prompt is not None else self.server.template(body)
                    written += self.server.complete_name(prompt, written)
            except Exception as error:  # noqa: BLE001 - a rival that cannot be read is left out
                self._unread.append({"token": token, "failed": type(error).__name__})
                continue
            at = written.find(fmt.name_open)
            names.append(written[at + len(fmt.name_open):].split(fmt.name_stop)[0].strip() if at >= 0 else "")
        # A rival closed on the plain name of a renamed tool (audio_volume, an older catalog's) is that tool.
        names = [self.wires.name(op) if (op := self.wires.known(n)) else n for n in names]
        options = {n: described[n] for n in dict.fromkeys(names) if n in described and n != ASK}
        return {**options, ASK: OPTION_TEXT[ASK], ANSWER: OPTION_TEXT[ANSWER]}

    def _result(self, request_id: Any, turn: dict[str, Any], call: dict[str, Any] | None, reply: dict | None,
                stage: str, started: float, content: str) -> dict[str, Any]:
        result: dict[str, Any] = {"type": "turn.result", "id": request_id, "kind": "conversation", "operation": None,
                                  "arguments": None, "question": "", "reply": ""}
        closed = turn.pop("ask_closed", False)  # this decision follows a question not asked again (aid «ask_once»)
        if call is not None and call["wire"] == "ask_user":
            question = " ".join(str(call["arguments"].get("question") or "").split())
            later = [c["id"] for c in turn.get("queue") or []]
            turn["queue"], turn["awaiting"] = [], None
            folded = " ".join(re.findall(r"[^\W_]+", _fold(question)))
            alike = any(difflib.SequenceMatcher(None, folded, asked).ratio() >= ASKED_ALIKE
                        for asked in turn.get("questions", []))
            echo = not alike and _echoes(folded, turn["text"])
            same = not alike and not echo and _same_twice(folded)
            if folded and _aid_on("ask_once") and (closed or alike or echo or same):
                closed = closed or ((echo or same) and turn.get("echoed", False))
                not_run = (ASKED_CLOSED_NOT_RUN if closed else ASKED_AGAIN_NOT_RUN if alike
                           else ASKED_SAME_NOT_RUN if same else ASKED_ECHO_NOT_RUN)
                for call_id in [call["id"], *later]:
                    turn["conv"].append({"role": "tool", "tool_call_id": call_id,
                                         "content": not_run if call_id == call["id"] else NOT_RUN})
                self._log(stage, started, reply, text=None if turn.get("private") else turn["text"],
                          kind=("ask_same" if same else "ask_echo") if (same or echo) and not closed
                          else "ask_repeat_closed", operation=None,
                          arguments=None, content=None)
                # Feria 2026-10-27: the decision after it had no tools, though the answer to the question asked for one
                # (the topic of a presentation to make: it said it could not make it without one). It keeps them; only
                # asking is closed in it, and asking there again ends the turn in words. After an echo asking stays
                # open (a datum the person did not give); a second echo in the turn ends it in words.
                turn["ask_closed"] = alike and not closed
                turn["echoed"] = turn.get("echoed", False) or echo or same
                return self._next(request_id, stage, turn, final=closed)
            # Encargo 119: only the turn's first question, before anything ran and with nothing waiting for a yes; the
            # model may still ask it, and then it is asked.
            front = turn.pop("front", "") if stage == "turn.decide" else ""
            if folded and front and not turn.get("pending") and not turn.get("answering") and _aid_on("front_not_asked"):
                for call_id in [call["id"], *later]:
                    content = FRONT_NOT_ASKED.format(window=front)
                    turn["conv"].append({"role": "tool", "tool_call_id": call_id, "content": json.dumps(
                        {"status": "not_run", "reason": content}, ensure_ascii=False) if call_id == call["id"] else NOT_RUN})
                self._log(stage, started, reply, text=None if turn.get("private") else turn["text"],
                          kind="ask_front", operation=None, arguments=None, content=None)
                return self._next(request_id, stage, turn)
            if folded:
                turn.setdefault("questions", []).append(folded)
            if question:
                turn["asked"], turn["after_asked"] = call["id"], later
                turn["asked_question"] = question
                result.update(kind="clarify", question=question)
            else:
                # An empty question asks nothing: it and the calls after it did not run, and what the model wrote
                # beside it is its answer.
                for call_id in [call["id"], *later]:
                    turn["conv"].append({"role": "tool", "tool_call_id": call_id, "content": NOT_RUN})
                if not content:
                    # Nothing to say beside it: the model answers in words from what ran (an empty reply after an
                    # action was a failed turn that never told what happened; round 2).
                    self._log(stage, started, reply, text=None if turn.get("private") else turn["text"],
                              kind="ask_user_empty", operation=None, arguments=None, content=None)
                    return self._next(request_id, stage, turn, final=True)
                result.update(reply=content)
        elif call is not None and call["wire"] == CONFIRM["function"]["name"] and not turn.get("pending"):
            # A question that ended unanswered just before these words is told once, as what it is, and the model may
            # call that tool again (the kernel asks again for that exact invocation) or answer in words.
            ended = turn.pop("ended", None)
            # uso-90 (held-out c90-H4/H5): «entra con mi cuenta…», the click held for the person's «sí», and the model
            # called confirm_pending yes itself in the same turn; told «nothing pending», it said «No hay nada pendiente
            # para confirmar» and asked nothing. A call held in this turn waits for a question not asked yet.
            held = not ended and any(r.get("outcome") == WAITS_FOR_YES for r in turn.get("receipts") or [])
            told = (ended_result(ended, self.wires.name) if ended else NOT_ASKED_YET if held else NOTHING_PENDING)
            for call_id in [call["id"], *(c["id"] for c in turn.get("queue") or [])]:
                turn["conv"].append({"role": "tool", "tool_call_id": call_id,
                                     "content": told if call_id == call["id"] else NOT_RUN})
            turn["queue"], turn["awaiting"] = [], None
            self._log(stage, started, reply, text=None if turn.get("private") else turn["text"],
                      kind="confirmation_ended" if ended else "not_asked_yet" if held else "nothing_pending",
                      operation=ended["operation"] if ended else None, arguments=None, content=None)
            return self._next(request_id, stage, turn, final=not ended)
        elif call is not None and call["wire"] == CALCULATE["function"]["name"]:
            # Computed here, never handed to the App; what the model wrote beside it waits for the value. Code review
            # 2026-10-27: the App's step budget never sees these calls, so the same expression again closes the turn's
            # calls, as a repeat the App runs does (same_call_closes).
            computed = turn.setdefault("calculated", [])
            if _call_key(call["arguments"]) in computed and _aid_on("same_call_closes"):
                return self._close_repeat(request_id, turn, call, reply, stage, started, "same_call_closed",
                                          SAME_CALL_NOT_RUN, SAME_CALL_REFUSED)
            computed.append(_call_key(call["arguments"]))
            kind = "calculated"
            expression = str(call["arguments"].get("expression") or "")
            try:
                told = json.dumps({"status": "completed", "value": evaluate(expression)}, ensure_ascii=False)
                if _aid_on("unsourced_number"):
                    told += unsourced_note(expression, turn["conv"])
                    if _t("[Ayuda: ") in told:
                        turn.setdefault("unsourced", []).append(_unsourced_entry(
                            expression, turn["conv"], evaluate(expression)))
            except ValueError as error:
                told, kind = json.dumps({"status": "failed", "error": str(error)}), "calculation_failed"
            for call_id in [call["id"], *(c["id"] for c in turn.get("queue") or [])]:
                turn["conv"].append({"role": "tool", "tool_call_id": call_id,
                                     "content": told if call_id == call["id"] else CALCULATED_FIRST})
            turn["queue"], turn["awaiting"] = [], None
            self._log(stage, started, reply, text=None if turn.get("private") else turn["text"], kind=kind,
                      operation=None, arguments=None if turn.get("private") else call["arguments"], content=None)
            # Code review 2026-10-27: new expressions each time never reach the App's budget either; past
            # CALCULATIONS the answer is in words.
            return self._next(request_id, "turn.continue", turn, final=len(computed) >= CALCULATIONS)
        elif call is not None and self.wire_to_op.get(call["wire"]) == "baxy.routines" and not call.get("mind"):
            # RUT7 (RUTINAS.md §5 d): the model's own call of baxy.routines carries nothing: it opens the guide, here,
            # and BAXY's words are its first question. Never handed to the App; what the model wrote beside it and the
            # calls after it are not said nor run (the person is now answering the guide).
            for call_id in [call["id"], *(c["id"] for c in turn.get("queue") or [])]:
                turn["conv"].append({"role": "tool", "tool_call_id": call_id,
                                     "content": GUIDE_OPENED if call_id == call["id"] else NOT_RUN})
            turn["queue"], turn["awaiting"] = [], None
            # INT36G: with routines of theirs, their words may be about one of them («borra la de las 10:00»): read
            # first which (_routine_have); a new one, other, or unreadable opens the guide of a new one as before.
            content, action = self._routine_have(str(turn["text"])), None
            if content is not None:
                content, action = content
                if self._asked_it(turn):
                    return self._guide_answered(request_id, turn, self._guide, str(turn["text"]), False)
            else:
                # DIAX1 (the owner's F4 after a question of BAXY, where the one-breath form is not taken by itself):
                # the model asked for the routine, and its words are still split by their form when they have it
                # («cuando te diga X …»: a routine of a word, its order the words after it).
                formed = routine_guide.heard(str(turn["text"]), self.lang)
                guide = (formed.guide if formed is not None and formed.action == "new" and formed.guide is not None
                         and formed.guide.kind == "word" else routine_guide.Guide(lang=routine_guide.lang_of(self.lang)))
                guide.known = self.routines
                self._guide, self._guide_at = guide, time.monotonic()
                # RUT14: the model asked for a routine because of what the person said: those words are read (typed) and
                # BAXY asks only what they did not say, or repeats the whole routine for their «sí».
                read = guide.kind is None or bool(guide.after)
                content = ((formed.said if formed is not None and formed.guide is guide else "")
                           or (self._guide_filled(guide, str(turn["text"])) if read else "") or guide.question())
            message = {"role": "assistant", "content": content}
            turn["conv"].append(message)
            if self._guide is not None and self._guide_mark is None:
                self._guide_mark = turn.get("began"), message   # DIAX13: where its exchange begins (_fold_guide)
            if self.foresee is not None:
                try:
                    self.foresee(content, True)
                except Exception:  # noqa: BLE001 - a failing look-ahead never fails the answer
                    pass
            self._log("turn.routine_order", started, None, action=action or "new",
                      lang=routine_guide.lang_of(self.lang), step=self._guide.step if self._guide else None, model=True)
            call = None
            result.update(reply=content)
        elif call is not None:
            name = (CONFIRM_OPERATION if call["wire"] == CONFIRM["function"]["name"]
                    else self.wire_to_op.get(call["wire"]) or self.withheld.get(call["wire"], call["wire"]))
            if (name == CONFIRM_OPERATION and turn.get("pending") and call["arguments"].get("answer") == "yes"
                    and turn.get("their_yes") != CONFIRM_OPERATION):
                # SIS3: the model's yes is not the person's; their words were read as no yes (_their_answer).
                # REM2 (REV13 A-1): answered here, its receipt said «it still waits», but the App dropped what waited at
                # the end of the turn: the line asking again was published as a line of this turn after a question of
                # the last (NativeTurnLoop.Publish, DropLeftBehind), and the next «sí» found nothing. The App is told
                # «unclear» (AskedAgain: it keeps waiting and the next line is its question again), and the model reads
                # why (NOT_THEIR_YES, continue_turn) when the App says it waits; the calls behind it do not run.
                for later in turn.get("queue") or []:
                    turn["conv"].append({"role": "tool", "tool_call_id": later["id"], "content": _not_run_after(later)})
                # REM4 (REV14 A-R3): read as no too, still «unclear», never «no» given for them (SIS3, banco: questions
                # read as no, 3 of 3); a line after it that asks nothing drops it in the App (NativeTurnLoop.Publish).
                turn["queue"], turn["not_their_yes"] = [], call["id"]
                call = {**call, "arguments": {"answer": "unclear"}}
            refused = self._repeat_refused(turn, name, call) or self._effect_done(turn, call)
            if refused:
                # GUA9 (RVT5 A3): the same close held while its dialog waits leaves the turn's tools open once, so the
                # model can still press the button the person's words ask for (it says how); a second one ends them.
                again = refused[0] == "dialog_close_again" and not turn.get("dialog_again")
                turn["dialog_again"] = turn.get("dialog_again") or refused[0] == "dialog_close_again"
                if refused[0] == "effect_done":
                    # REPE1: so does the first call already done (the model may go on with the next step of what was
                    # asked); a second one ends them.
                    again, turn["effect_again"] = not turn.get("effect_again"), True
                return self._close_repeat(request_id, turn, call, reply, stage, started, *refused, final=not again)
            unopened = self._unopened(turn, call)
            if unopened:
                held = json.loads(unopened)
                turn["window_told" if "window" in held else "unopened_told"] = True
                refused = UNOPENED_REFUSED if "application" in held else UNSEEN_REFUSED
                return self._held_back(request_id, turn, call, reply, stage, started, unopened, refused, "unopened_app")
            unsaid = self._unsaid_file(turn, name, call)
            if unsaid:
                turn["file_told"] = True
                return self._held_back(request_id, turn, call, reply, stage, started, unsaid, FILE_UNSAID_REFUSED,
                                       "said_file_name")
            unsaid = self._unsaid_destination(turn, name, call)
            if unsaid:
                turn["destination_told"] = True
                return self._held_back(request_id, turn, call, reply, stage, started, unsaid,
                                       DESTINATION_UNSAID_REFUSED, "said_destination")
            if self._ring_not_asked(turn, name, call):
                return self._held_back(request_id, turn, call, reply, stage, started, RING_NOT_ASKED,
                                       RING_NOT_ASKED_REFUSED, "ring_not_asked")
            unsaid = self._unsaid_place(turn, name, call)
            if unsaid:
                turn["place_told"] = True
                return self._held_back(request_id, turn, call, reply, stage, started, unsaid, PLACE_UNSAID_REFUSED,
                                       "said_place")
            unsaid = self._unsaid_app(turn, name, call)
            # CONS1 (VIVO33 caso 31, E 1 de 2; banco: «abre administrator» opened «Windows PowerShell» after the guard had held
            # «Command Prompt»): an app_open the guard has already held once in this turn, and whose name nobody said either,
            # is no longer held back to the model but goes on. CONF1 (orden del propietario 30-11: abrir va directo en
            # Normal, 00_IDENTIDAD): it goes unmarked, and the App opens it; a wrong application opened is the model's.
            app_unnamed = bool(unsaid) and bool(turn.get("app_told")) and name not in CLOSE_OPS
            if unsaid and not app_unnamed:
                turn["app_told"] = True
                return self._held_back(request_id, turn, call, reply, stage, started, unsaid,
                                       APP_UNCLOSED_REFUSED if name in CLOSE_OPS else APP_UNSAID_REFUSED, "said_app")
            bypass = name in ("baxy.settings.set", "baxy_settings_set") and _bypass()
            unsaid = self._unsaid_setting(turn, name, call, bypass)
            # LEYSET1B (banco: held and given back, a setting asked for by what it is was not called again and the 4B
            # said «cuando cierres BAXY, seguiré en la bandeja» unchanged): in Normal mode it does not go back to the
            # model but on, marked «unnamed», and the App holds it for the person's «sí» with the row and the value on
            # its card (NativeTurnLoop.HeldForTheYes, cause setting_not_named). In Bypass there is no «sí»: held once
            # and given back as data, as before, with SET159's names (SETTING_NAMES_BYPASS).
            setting_unnamed = bool(unsaid) and not bypass
            if unsaid and not setting_unnamed:
                turn.setdefault("setting_told", []).append(str(call["arguments"].get("setting") or "").strip())
                return self._held_back(request_id, turn, call, reply, stage, started, unsaid, SETTING_UNSAID_REFUSED,
                                       "said_setting")
            window_id = self._close_that_window(turn, name, call)
            if window_id:
                call = {**call, "arguments": {"windowId": window_id}}
            several = "" if window_id else self._close_many(turn, name, call)
            if several:
                turn["many_told"] = True
                return self._held_back(request_id, turn, call, reply, stage, started, several, CLOSE_MANY_REFUSED, "close_one")
            several = "" if window_id else self._close_named(turn, name, call)
            if several:
                turn["named_told"] = turn.get("named_told", 0) + 1
                return self._held_back(request_id, turn, call, reply, stage, started, several, CLOSE_MANY_REFUSED, "close_one")
            longer, longer_refused = self._longer_app(turn, name, call)
            if longer:
                turn["app_whole_told"] = True
                return self._held_back(request_id, turn, call, reply, stage, started, longer, longer_refused,
                                       "said_app_whole")
            other = self._store_said(turn, name, call)
            if other:
                turn["store_told"] = True
                return self._held_back(request_id, turn, call, reply, stage, started, other, STORE_SAID_REFUSED,
                                       "said_store")
            untitled, untitled_refused = self._title_unsaid(turn, name, call)
            # APPB14: once in a turn back to the model; made again in that turn (the same or another title not theirs),
            # it goes on (CONF1: unmarked; it was held by the App for their «sí»), as CONS1 does.
            title_unsaid = bool(untitled) and bool(turn.get("title_told"))
            if untitled and not title_unsaid:
                turn["title_told"] = True
                return self._held_back(request_id, turn, call, reply, stage, started, untitled, untitled_refused,
                                       "said_title")
            unsaid = self._ring_days(turn, name, call)
            if unsaid and turn.get("days_told"):
                # VIVA2: a daily call on days said as every week was held already: no escape of «once»
                return self._close_repeat(request_id, turn, call, reply, stage, started, "said_days",
                                          unsaid, RING_DAYS_REFUSED)
            if unsaid:
                turn["days_told"] = True
                return self._held_back(request_id, turn, call, reply, stage, started, unsaid, RING_DAYS_REFUSED,
                                       "said_days")
            engine = self._engine_said(turn, name, call)
            if engine is not None:
                turn["engine_told"] = True
                return self._held_back(request_id, turn, call, reply, stage, started, engine, ENGINE_SAID_REFUSED,
                                       "said_engine")
            sent = self._recalled_sent(turn, name, call)
            if sent and turn.get("beat") and turn.get("recalled_told"):
                return self._close_repeat(request_id, turn, call, reply, stage, started, "recalled_sent",
                                          RECALLED_SENT_AGAIN, RECALLED_SENT_REFUSED)
            if sent and turn.get("beat"):
                # Nobody asked a heartbeat and nobody is there to answer a card: it never sends the name.
                turn["recalled_told"] = True
                return self._held_back(request_id, turn, call, reply, stage, started, recalled_not_run(sent, call["wire"]),
                                       RECALLED_SENT_REFUSED, "recalled_sent")
            left_out =self._left_out(turn, name, call)
            if left_out:
                return self._left_out_back(request_id, turn, call, reply, stage, started, left_out)
            unnamed = self._exit_unnamed(turn, name)
            if unnamed is not None:
                turn["exit_told"] = True
                return self._held_back(request_id, turn, call, reply, stage, started, exit_unnamed_not_run(unnamed),
                                       EXIT_UNNAMED_REFUSED, "exit_unnamed")
            unnamed_power = self._power_unnamed(turn, name, call)
            if unnamed_power is not None and turn.get("power_told"):
                return self._close_repeat(request_id, turn, call, reply, stage, started, "power_unnamed",
                                          POWER_UNNAMED_AGAIN, POWER_UNNAMED_REFUSED)
            if unnamed_power is not None:
                turn["power_told"] = True
                return self._held_back(request_id, turn, call, reply, stage, started,
                                       power_unnamed_not_run(call["wire"], *unnamed_power, turn.get("front") or ""),
                                       POWER_UNNAMED_REFUSED, "power_unnamed")
            if self._power_on_again(turn, name, call):
                turn["power_again_told"] = True
                return self._held_back(request_id, turn, call, reply, stage, started,
                                       power_on_again_not_run(call["wire"]), POWER_AGAIN_REFUSED, "power_on_again")
            unsaid = self._unsaid_process(turn, name, call)
            if unsaid and turn.get("process_told"):
                return self._close_repeat(request_id, turn, call, reply, stage, started, "said_process",
                                          PROCESS_UNSAID_AGAIN, PROCESS_UNSAID_REFUSED)
            if unsaid:
                turn["process_told"] = True
                return self._held_back(request_id, turn, call, reply, stage, started, unsaid, PROCESS_UNSAID_REFUSED,
                                       "said_process")
            if self._scope_unsaid(turn, name, call):
                if turn.get("scope_told"):
                    return self._close_repeat(request_id, turn, call, reply, stage, started, "said_scope",
                                              SCOPE_UNSAID_AGAIN, SCOPE_UNSAID_REFUSED)
                turn["scope_told"] = True
                return self._held_back(request_id, turn, call, reply, stage, started,
                                       scope_unsaid_not_run(call["wire"], SCOPE_REACH[self._scope_op(name)],
                                                            str(turn.get("said") or turn.get("text") or "")),
                                       SCOPE_UNSAID_REFUSED, "said_scope")
            cut_address = self._cut_address(turn, call)
            if cut_address is not None:
                return self._cut_address_back(request_id, turn, call, reply, stage, started, cut_address)
            turn["awaiting"] = call["id"]
            turn["calling"] = name
            turn["calling_args"] = json.dumps(call["arguments"], sort_keys=True, ensure_ascii=False)
            arguments = self._expand({**call["arguments"], **self.constants.get(name, {})})
            if name == "web.fetch":
                arguments = web_focus.widen(arguments)  # goal h-web: it reads a wider part
            if name == "baxy.routines":
                # RUT1: the store keeps operations, those off in the profile too (the App refuses those steps).
                arguments = routines.named_steps(arguments, {**self.withheld, **self.wire_to_op})
            result.update(kind="action", operation=name, arguments=arguments)
            if turn.get("their_yes") == name:
                result["theirYes"] = True  # SIS3: the person's yes, read by _their_answer, goes with this step
            # CONF1 (revisión de privacidad a ciegas de CONF1): an app_open nobody named that carries a value to put in
            # a place (placeValue: a store's or a player's search, which goes out to its server) is still marked for the
            # App to hold, as before; one without it opens.
            if self._close_unnamed(turn, name, call) or (app_unnamed and str(call["arguments"].get("placeValue") or "").strip()):
                # CONS6: the App holds it for the person's «sí» (NativeTurnLoop.HeldForTheYes, cause app_not_named).
                result["unnamed"] = True
            if setting_unnamed:
                # LEYSET1B: the App holds it for the person's «sí» (NativeTurnLoop.HeldForTheYes, cause setting_not_named).
                result["unnamed"] = True
            # APPB14: a new document whose title (or title and text) is not the person's, made again after it went back
            # once, went marked for the App to hold for their «sí»; CONF1 (orden del propietario 30-11: crear en lo
            # propio va directo, 00_IDENTIDAD): it goes on unmarked, and the App creates it.
            if sent:
                # PRIV4 (RVS41 A1): the App holds it for the person's «Sí» (NativeTurnLoop.HeldForTheYes, cause
                # memory_name), as any call it holds: the card or confirm_pending, typed, and the rules a spoken answer
                # already has. No message of theirs is read as that «sí».
                result["recalled"] = True
            if turn.get("unsure") is call:
                result["unsure"] = True
        elif content:
            result.update(reply=content)
        doubt_of = {"doubt_of": turn.pop("doubt_of")} if "doubt_of" in turn else {}
        if str(result["operation"] or "").startswith("memory.") or str(doubt_of.get("doubt_of")).startswith("memory."):
            turn["private"] = True
        private = bool(turn.get("private"))
        # What the person keeps in memory stays out of the trace, as in the App's (NativeTurnLoop): from the memory
        # call on, their words, the calls' arguments and the model's text.
        self._log(stage, started, reply, text=None if private else turn["text"],
                  kind="doubt_unsure" if result.get("unsure") else result["kind"], operation=result["operation"], arguments=call["arguments"] if call and not private else None,
                  content=None if private else content, **doubt_of)
        return result

    @staticmethod
    def _asked_of(conv: list[dict[str, Any]], text: str, label: str) -> bool:
        """Whether what BAXY said just before the person's last words was a question that names this label. Cosecha 05-11:
        «¿Le doy a «SALIR»?», «sí, sale»: the click came back «the person did not ask to close anything», and they had to
        say it a third time, in the words the rule reads. The answer to it is the model's to read."""
        wanted = _fold(label).strip()
        words = next((i for i in range(len(conv) - 1, -1, -1)
                      if conv[i].get("role") == "user" and str(conv[i].get("content") or "").startswith(text)), 0)
        before = next((str(m.get("content")) for m in reversed(conv[:words])
                       if m.get("role") == "assistant" and str(m.get("content") or "").strip()), "")
        return "?" in before and bool(wanted) and re.search(rf"(?<!\w){re.escape(wanted)}(?!\w)", _fold(before)) is not None

    @staticmethod
    def _repeat_refused(turn: dict[str, Any], name: str, call: dict[str, Any]) -> tuple[str, str, str] | None:
        """Aids «same_call_closes» and «look_click_cap» (LOOK_CLICK_PAIRS): whether this call of the model is one the
        mind does not hand to the App, as (the trace's kind, its result, its facts); None: it runs."""
        arguments = _call_key(call["arguments"])
        if (call["wire"] == "input_visible_click" and _aid_on("close_unsaid")
                and _CLOSES.match(_fold(str(call["arguments"].get("label") or "")))
                and not _CLOSE_SAID.search(_fold(str(turn.get("text") or "")))
                and not Mind._asked_of(turn["conv"], str(turn.get("text") or ""), str(call["arguments"].get("label") or ""))):
            return "close_unsaid", CLOSE_NOT_RUN, CLOSE_REFUSED
        # Aid «dialog_close_again» (GUA7): the same close as the one whose dialog the App checked is still waiting.
        from .close_dialog import CLOSES
        waiting = turn.get("dialog")
        if (waiting is not None and waiting.app and name.replace("_", ".") in CLOSES
                and _aid_on("dialog_close_again")
                and _fold(str(call["arguments"].get("appId") or "")).strip() == _fold(waiting.app).strip()):
            buttons = ", ".join(f"«{b}»" for b in waiting.buttons)
            reason = DIALOG_CLOSE_AGAIN.format(app=waiting.app, buttons=buttons or "not read",
                                               press=(turn.get("dialog_press") or "") if buttons else "")
            held = json.dumps({"status": "not_run", "reason": reason}, ensure_ascii=False)
            return "dialog_close_again", held, DIALOG_CLOSE_AGAIN_REFUSED
        # Since the last other call that acted, whatever it said (a window already gone, an app opened: the same close
        # runs again); its first result since then is the earlier one.
        unchanged, first = False, None
        for receipt in turn.get("receipts") or []:
            if _same_ended(receipt, call["wire"], call["arguments"], VERIFICATION["unchanged"], SET_BY_SAME):
                unchanged, first = True, first or receipt
            elif not receipt.get("read"):
                unchanged = False
                first = receipt if _same_ended(receipt, call["wire"], call["arguments"], *COMPLETED_OUTCOMES) else None
        if unchanged and first and _aid_on("same_call_closes"):
            return ("unchanged_closed", json.dumps({**UNCHANGED_NOT_RUN, "earlier": json.loads(first["observation"])},
                                                   ensure_ascii=False), UNCHANGED_REFUSED)
        if turn.get("same_told_call") == [name, arguments] and _aid_on("same_call_closes"):
            return "same_call_closed", SAME_CALL_NOT_RUN, SAME_CALL_REFUSED
        if (call["wire"] == "input_visible_click" and turn.get("look") and _aid_on("look_click_cap")
                and (turn.get("look_clicks") or {}).get(json.dumps([*turn["look"], arguments], ensure_ascii=False),
                                                       0) >= LOOK_CLICK_PAIRS):
            return "look_click_closed", LOOK_CLICK_NOT_RUN, LOOK_CLICK_REFUSED
        # Uso real 2026-10-26: the same click on Spotify («Reproducir», the same index) failed five times in a row
        # (protected_window), a look between each that never saw quite the same, for a minute and a half: a click that
        # did not complete LOOK_CLICK_PAIRS times with these arguments since the last call that changed something is
        # not made again, whatever the looks saw (after «Archivo» opened its menu, «Guardar como» runs again).
        if call["wire"] == "input_visible_click" and _aid_on("look_click_cap"):
            missed = 0
            for receipt in turn.get("receipts") or []:
                if receipt.get("completed") and not receipt.get("read"):
                    missed = 0
                elif (receipt.get("tool") == call["wire"] and not receipt.get("completed")
                      and _call_key(receipt.get("arguments") or {}) == arguments):
                    missed += 1
            if missed >= LOOK_CLICK_PAIRS:
                return "look_click_closed", LOOK_CLICK_NOT_RUN, LOOK_CLICK_REFUSED
        # Uso real 2026-10-26: «qué es la inteligencia artificial» read the same Wikipedia page 14 times, only its
        # maximumCharacters going up by 1000, 43 s for one sentence (same_call_closes never saw the same arguments): a
        # page already read LOOK_CLICK_PAIRS times in the turn is not read again, whatever the size asked.
        if call["wire"] == "web_fetch" and _aid_on("same_call_closes"):
            url = str(call["arguments"].get("url") or "").strip().rstrip("/")
            read = sum(r.get("tool") == "web_fetch"
                       and str((r.get("arguments") or {}).get("url") or "").strip().rstrip("/") == url
                       for r in turn.get("receipts") or [])
            if url and read >= LOOK_CLICK_PAIRS:
                return "same_call_closed", SAME_CALL_NOT_RUN, SAME_CALL_REFUSED
        # Uso real 2026-10-26: «baja el volumen a 30» unmuted the PC, then muted it, then unmuted it… seven times, the
        # person having asked for neither: a call that only turns back a yes/no an earlier call of the same operation
        # set in this turn (it would undo what the turn did) is not made.
        earlier = next((r for r in reversed(turn.get("receipts") or []) if r.get("tool") == call["wire"]
                        and r.get("completed") and not r.get("read")
                        and _flips(r.get("arguments") or {}, call["arguments"])), None)
        if earlier is not None and _aid_on("same_call_closes"):
            return "flip_closed", *flip_not_run(earlier.get("arguments") or {}, call["arguments"])
        return None

    def _effect_done(self, turn: dict[str, Any], call: dict[str, Any]) -> tuple[str, str, str] | None:
        """Aid «effect_done» (EFFECT_DONE_NOT_RUN): this call already completed with these arguments in this turn of the
        person, no other call acted since, and its catalog says that making it again adds nothing: (the trace's kind,
        its result with the first one's, its facts); None: it runs. Only the form is compared (the tool, its arguments
        as _call_key writes them); a call that failed, or whose effect is uncertain, is no earlier one."""
        if not _aid_on("effect_done") or _repeat_adds(self.adds.get(call["wire"]), call["arguments"]) is not False:
            return None
        arguments, first, done = _call_key(call["arguments"]), None, 0
        # What acted (ACTED): one that only gave its output (a list of the same tool), came back unchanged or failed
        # changed nothing; a tool with no fact of its own (a command: RVR1 A5) may have changed anything.
        acted = tuple(VERIFICATION[kind] for kind in ACTED)
        for receipt in turn.get("receipts") or []:
            if receipt.get("read") or not receipt.get("completed"):
                continue
            same = receipt.get("tool") == call["wire"] and _call_key(receipt.get("arguments") or {}) == arguments
            sure = not (isinstance(ended := _loaded(receipt.get("observation")), dict)
                        and ended.get("effectUncertain") is True)
            done += same and sure
            if not same and (str(receipt.get("outcome") or "").startswith(acted)
                             or receipt.get("tool") not in self.adds):
                first = None  # another call that acted: what it did may have undone the first one
            elif same and sure and first is None:
                first = receipt
        if first is None:
            return None
        ended = str(first.get("outcome") or "").partition(";")[0].strip()
        # REPE2 (DI02, «puse dos eventos» with one made): that it was not made and how many were made are said as data too.
        # Last, after the reason and what to tell: with the data first the 4B made up a reason of its own («no puedo crear
        # dos notas con el mismo título», 3 samples, none of the repe1 form), as with the earlier wordings of the reason
        # (DI01, DI03); with the data last the same seeds gave none (INFORME_REPE2).
        result = {"status": "not_run", "reason": EFFECT_DONE_NOT_RUN.format(ended=ended, n=done),
                  "earlier": _loaded(first.get("observation")), "next": EFFECT_DONE_NEXT,
                  "made": False, "timesMadeInThisTurn": done}
        return "effect_done", json.dumps(result, ensure_ascii=False), EFFECT_DONE_REFUSED.format(ended=ended, n=done)

    def _close_repeat(self, request_id: Any, turn: dict[str, Any], call: dict[str, Any], reply: dict | None,
                      stage: str, started: float, kind: str, result: str, refused: str,
                      final: bool = True) -> dict[str, Any]:
        """A refused repeat (_repeat_refused) ends its turn's calls: it and the calls queued behind it do not run, its
        result says why with the turn's facts, and the model answers in words from what the results show, as when the
        App closes a turn (NO_MORE_CALLS). Not ``final``: the same, with the turn's tools still open."""
        done = turn.setdefault("done", [])
        done.append(f"{call['wire']} → {refused}")
        if not final:
            # RVR1 A4: with the tools still open, the calls written behind it did not run either: the line says so.
            done += [f"{later['wire']} → {GIST_NOT_RUN}" for later in turn.get("queue") or []]
        line = _said_once(done) if _aid_on("facts_once") else done
        for later in [call, *(turn.get("queue") or [])]:
            told = (result + TURN_FACTS + "; ".join(line) + "]" + (NO_MORE_CALLS if final else "") if later is call
                    else NOT_RUN if final else NOT_RUN_BEHIND)
            turn["conv"].append({"role": "tool", "tool_call_id": later["id"], "content": told})
            turn.setdefault("receipts", []).append({
                "op": self.wire_to_op.get(later["wire"], later["wire"]), "tool": later["wire"],
                "arguments": later["arguments"],
                "observation": result if later is call else NOT_RUN if final else NOT_RUN_BEHIND,
                "outcome": GIST_NOT_RUN, "completed": False,
                "read": self.risk.get(later["wire"]) == "read_only"})
        turn["queue"], turn["awaiting"] = [], None
        private = bool(turn.get("private"))
        self._log(stage, started, reply, text=None if private else turn["text"], kind=kind,
                  operation=self.wire_to_op.get(call["wire"], call["wire"]),
                  arguments=None if private else call["arguments"], content=None)
        return self._next(request_id, stage, turn, final=final)

    def _unopened(self, turn: dict[str, Any], call: dict[str, Any]) -> str:
        """Aid «unopened_app», when this call types or presses a key and the turn has not told it yet: the result that
        holds it, or empty and it runs. Held: a window number no result of the conversation showed (I7); with no window
        and no field, the installed applications the person's words in this turn name when no completed call of the
        turn opened, focused or resolved any of them, or acted naming one (a name that is in a text typed in this turn
        is what is written, not where); and, with none named, the window in front that no result showed, in a turn
        where no call acted (I7)."""
        arguments = call["arguments"]
        receipts = turn.get("receipts") or []

        def targeted(given: dict[str, Any]) -> bool:
            return any(given.get(key) not in (None, "") for key in TARGET_ARGUMENTS)

        if call["wire"] not in WRITES_TO_FRONT or turn.get("beat") or not _aid_on("unopened_app"):
            return ""
        # I13 (R5-2): the window in front the mind told instead of a question (ask_front) is no call that found it: with
        # it counted as shown (I12, R4's A2), «escribe hola en la ventana de Zumbalo» asked first and went into it.
        results = [str(m.get("content") or "") for m in turn["conv"] if m.get("role") == "tool"]
        results = [content for content in results if not content.startswith(NOT_RUN_MARK)]
        shown = " ".join(results)
        window = arguments.get("window")
        # Its own once per turn (I7 bench: told the window in front, the model typed again with «window»: 1).
        if window not in (None, "") and not isinstance(window, bool):
            number = re.escape(str(window))
            return "" if turn.get("window_told") or re.search(_SHOWN_WINDOW.format(number=number), shown,
                                                                re.IGNORECASE) else unseen_window_not_run(window)
        if turn.get("unopened_told"):
            return ""
        # Not when the turn already acts on a window it looked at (a typing with window, then its Enter).
        if targeted(arguments) or any(r.get("completed") and targeted(r.get("arguments") or {}) for r in receipts):
            return ""
        said = _words(str(turn.get("said") or turn.get("text") or ""))
        written = [arguments, *(r.get("arguments") or {} for r in receipts if r.get("tool") in WRITES_TO_FRONT)]
        typed = _words(" ".join(str(given.get(key) or "") for given in written for key in ("text", "replacing")))
        named = [name for name in dict.fromkeys(self.names)
                 if _words(name).strip() and _PLACE.search(said.replace(_words(name), " \0 "))
                 and _words(name) not in typed]
        acted = [r for r in receipts if r.get("completed") and r.get("tool") not in WRITES_TO_FRONT
                 and (r.get("tool") in OPENS_WINDOW or not r.get("read"))]
        if named:
            reached = "".join(_words(json.dumps(r.get("arguments"), ensure_ascii=False) + " "
                                     + _as_read(r.get("observation"))) for r in acted)
            return "" if any(_words(name) in reached for name in named) else unopened_not_run(named)
        front = turn.get("in_front") or {}
        if acted or any(r.get("completed") for r in receipts if r.get("tool") in WRITES_TO_FRONT) or not any(
                str(front.get(key) or "").strip() for key in ("title", "process")) or _shows_window(front, results):
            return ""
        told = [str(m.get("content") or "") for m in turn["conv"] if m.get("role") == "tool"]
        return front_unseen_not_run(self._front_window(front), _shows_window(front, told, completed=False))

    def _unsaid_file(self, turn: dict[str, Any], name: str, call: dict[str, Any]) -> str:
        """Aid «said_file_name» (I7): the result that holds a file_write whose path writes a file of the same extension
        as one the person's words name, when neither those words nor any result of the conversation show the name it
        writes; empty, it runs. Said once in a turn."""
        # By operation and by wire name: a mind with no catalog yet knows only the wire (as ADDRESS_OPS).
        if name not in ("file.write", "file_write") or turn.get("beat") or turn.get("file_told") \
                or not _aid_on("said_file_name"):
            return ""
        written = re.split(r"[\\/]", str(call["arguments"].get("path") or ""))[-1].strip()
        leaf = _FILE_NAME.fullmatch(written)
        if not leaf:
            return ""
        words = str(turn.get("said") or turn.get("text") or "")
        said = list(dict.fromkeys(found.group(0) for found in _FILE_NAME.finditer(words)
                                  if found.group(1).lower() == leaf.group(1).lower()))
        shown = _fold(words + " " + " ".join(str(m.get("content") or "") for m in turn["conv"] if m.get("role") == "tool"
                                             and not str(m.get("content") or "").startswith(NOT_RUN_MARK)))
        if not said or re.search(rf"(?<!\w){re.escape(_fold(written))}(?!\w)", shown):
            return ""
        return file_unsaid_not_run(said, written)

    def _unsaid_destination(self, turn: dict[str, Any], name: str, call: dict[str, Any]) -> str:
        """Aid «said_destination» (FILEN159): the result that holds a move whose destination gives the file a name, not
        its own, that neither the person's words of the conversation nor BAXY's own they heard say (says_file_name);
        empty, it runs. A copy, and a destination with no file name, run. Said once in a turn."""
        if name not in ("filesystem.sandbox.move.named", "filesystem_sandbox_move_named") or turn.get("beat") \
                or turn.get("destination_told") or not _aid_on("said_destination"):
            return ""
        arguments = call["arguments"]
        if arguments.get("copy") is True:
            return ""
        destination = str(arguments.get("destinationRelativePath") or "")
        leaf = re.split(r"[\\/]", destination)[-1].strip()
        source = str(arguments.get("sourceFileName") or "")
        words = str(turn.get("said") or turn.get("text") or "")
        if not leaf or not words.strip() or _fold(leaf) == _fold(re.split(r"[\\/]", source)[-1].strip()):
            return ""
        if not _NAME_ROOT.search(leaf):
            # RVP17A D1: the core takes a folder alone as the destination and the file keeps its own name
            # (WindowsSandboxNamedFileAdapter.InFolder); a last part with no extension is not a file name, as for
            # «said_file_name», and what it did is the core's to say.
            return ""
        heard = max((at for at, m in enumerate(turn["conv"]) if m.get("role") == "user"
                     and not str(m.get("content") or "").startswith("[")), default=len(turn["conv"]))
        shown = " ".join([str(m.get("content") or "") for at, m in enumerate(turn["conv"])
                          if (m.get("role") == "user" or (m.get("role") == "assistant" and at < heard))
                          and not str(m.get("content") or "").startswith("[")] + [words])
        if says_file_name(leaf, shown):
            return ""
        return destination_unsaid_not_run(source, destination, leaf, words)

    def _unsaid_place(self, turn: dict[str, Any], name: str, call: dict[str, Any]) -> str:
        """Aid «said_place» (CLI1): the result that holds a weather call whose location neither the person's words of
        the conversation nor any of its results show, not even alike in spelling; empty, it runs. Said once in a
        turn."""
        if name not in ("weather.current", "weather_current") or turn.get("beat") or turn.get("place_told") \
                or not _aid_on("said_place"):
            return ""
        location = str(call["arguments"].get("location") or "").strip()
        place = location.split(",")[0]
        shown = " ".join([str(m.get("content") or "") for m in turn["conv"] if m.get("role") == "user"
                          and not str(m.get("content") or "").startswith("[")]
                         + [str(m.get("content") or "") for m in turn["conv"] if m.get("role") == "tool"
                            and not str(m.get("content") or "").startswith(NOT_RUN_MARK)]
                         + [str(turn.get("said") or turn.get("text") or "")])
        if not place.strip() or not _latin_only(place + shown):
            return ""
        seen = set(_words(shown).split())
        if any(_alike(word, other) for word in _words(place).split() if len(word) >= 3 for other in seen):
            return ""
        return place_unsaid_not_run(call["wire"], location)

    def _unsaid_setting(self, turn: dict[str, Any], name: str, call: dict[str, Any], bypass: bool = False) -> str:
        """Aid «said_setting» (SET159): the result that holds a baxy_settings_set whose setting none of its names (nor,
        for a language, a tool profile or a span of silence, a name of its value) shows in the person's words of the
        conversation or in BAXY's own they heard, not even alike in spelling; empty, it runs. A result's words do not
        count (a read of BAXY's state lists every setting). Said once per setting in a turn: the same setting called
        again runs as written."""
        if name not in ("baxy.settings.set", "baxy_settings_set") or turn.get("beat") or not _aid_on("said_setting"):
            return ""
        setting = str(call["arguments"].get("setting") or "").strip()
        value = str(call["arguments"].get("value") or "").strip()
        names = setting_names(setting, value, bypass)
        words = str(turn.get("said") or turn.get("text") or "")
        if not names or not words.strip() or setting in (turn.get("setting_told") or []):
            return ""
        heard = max((at for at, m in enumerate(turn["conv"]) if m.get("role") == "user"
                     and not str(m.get("content") or "").startswith("[")), default=len(turn["conv"]))
        shown = " ".join([str(m.get("content") or "") for at, m in enumerate(turn["conv"])
                          if (m.get("role") == "user" or (m.get("role") == "assistant" and at < heard))
                          and not str(m.get("content") or "").startswith("[")] + [words])
        if says_a_setting(names, shown):
            return ""
        return setting_unsaid_not_run(call["wire"], setting, value, words, bypass)

    def _unsaid_app(self, turn: dict[str, Any], name: str, call: dict[str, Any]) -> str:
        """Aid «said_app» (INT36A; app_close INT36F): the result that holds an app_open or app_close whose appId is a
        name of the installed list (opening, APPB18: or a name the data give one of the list) that neither the person's words of the conversation, BAXY's own nor any of its
        results show (nor, closing, the window in front when they spoke), not even alike in spelling; empty, it runs.
        Said once in a turn: an app_close after that runs; an app_open after that comes back all the same, and the
        caller sends it on for the person's «sí» (CONS1)."""
        if name not in ("app.open", "app_open", *CLOSE_OPS) or turn.get("beat") \
                or (name in CLOSE_OPS and turn.get("app_told")) or not _aid_on("said_app"):
            return ""
        app = str(call["arguments"].get("appId") or "").strip()
        words = str(turn.get("said") or turn.get("text") or "")
        front = (turn.get("in_front") or {}) if name in CLOSE_OPS else {}
        # VIVA2 (T23 of VIVO6): the name in the result of an ACTION is no word of the person's: game.store.search opened
        # Steam, its result said «Steam», and that legitimated the three app_open Steam that came after. A read's result
        # (a list, a search) still shows names. A result whose call is not known here, or whose risk is not, counts as before.
        wires = {call.get("id"): (call.get("function") or {}).get("name") for message in turn["conv"]
                 for call in message.get("tool_calls") or [] if isinstance(call, dict)}
        acted = {call_id for call_id, wire in wires.items() if self.risk.get(str(wire), "read_only") != "read_only"}
        # APPB18 (banco, lista del PC: «abre una aplicación cualquiera» → «Abro Spotify para ti.» with app_open Spotify,
        # opened with no card; APPB12 c10:6): BAXY's words count as an offer the person took only when the person spoke
        # after them; those it writes after their last words (with this very call, or a draft a note of the turn holds,
        # UNDONE_NOTE) nobody heard.
        # Closing, as before (revisión: INT36F saw a held close left open).
        heard = len(turn["conv"]) if name in CLOSE_OPS else max(
            (at for at, m in enumerate(turn["conv"]) if m.get("role") == "user"
             and not str(m.get("content") or "").startswith("[")), default=len(turn["conv"]))
        shown = " ".join([str(m.get("content") or "") for at, m in enumerate(turn["conv"])
                          if m.get("role") in ("user", "assistant") and (m.get("role") == "user" or at < heard)
                          and not str(m.get("content") or "").startswith("[")]
                         + [str(m.get("content") or "") for m in turn["conv"] if m.get("role") == "tool"
                            and not str(m.get("content") or "").startswith(NOT_RUN_MARK)
                            and m.get("tool_call_id") not in acted]
                         + [str(front.get("title") or ""), str(front.get("process") or ""), words])
        listed = self._listed(app)
        # APPB18 (VIVOPC10 B3: «ábreme un programa para escribir» → app_open {appId: "Notepad"}, the Bloc de notas opened
        # with no question 2 of 2): a name outside the list does not always fail as not installed; the core resolves it
        # (Windows runs notepad.exe). Opening, one the data give an installed name of the list (its other names in
        # app_aliases.v1.json, the data the kernel reads as well: «Notepad» → «Bloc de notas») is judged too: by its own
        # words and by those of that installed name. Any other name outside the list (revisión: «winword», «Microsoft
        # Photos», which the data do not resolve) and every one closing run as before. SETT1B: «Settings» is judged too, as
        # the Configuración the core resolves it to by the names of app_places.v1.json (_listed_as), though not said by them.
        standing = [] if listed or name in CLOSE_OPS else self._listed_as(app)
        # CALC4 (LECTOR_CALC2 §3; VIVO53 C1-X4: «abre algo para hacer cuentas» → app_open Calculator opened with no card
        # 5 of 5, the start's read of the installed list had failed): with no verified list nothing says what is
        # installed, and the core may open the name all the same (it reads the catalog in the opening itself). Opening,
        # such a name is judged too: by its own words and by another of its names in app_aliases.v1.json said
        # (_alias_said), not by one word of such a name (revisión: «windows» of «calculadora de windows» is no name said).
        unknown = name not in CLOSE_OPS and not listed and not standing and self.apps_unverified
        if not app or not words.strip() or (not listed and not standing and not unknown) or not _latin_only(app + shown):
            return ""
        seen = set(_words(shown).split())
        if says_a_word_of(app, shown):
            return ""
        # APPB18 (banco: «open the settings app» → Configuración, «open the snipping tool» → Recortes, «open notepad» →
        # Bloc de notas held, the model then asked or told a reason): opening, another name of it in app_aliases said
        # whole is it said, as closing (INT36F); whole only, as APPB12 («notitas» is alike «notas»), and not when their
        # words name another installed application too («abre paint, no el bloc»: which one is theirs is not read here).
        if name not in CLOSE_OPS and _alias_said(app, _words(shown), seen, alike=False) and not any(
                other != app and re.search(rf"(?<![^\W_]){re.escape(_fold(other))}(?![^\W_]|\+)", _fold(words))
                for other in self._installed_names()):  # with its signs: «Notepad++» is not «notepad»
            return ""
        if not listed and (_alias_said(app, _words(shown), seen)
                           or any(says_a_word_of(other, shown) for other in standing)):
            return ""
        # FIX19C: with a placeValue, made again it is marked «unnamed» (decide) and the App holds it, but not in Bypass.
        asks = name not in CLOSE_OPS and bool(str(call["arguments"].get("placeValue") or "").strip()) and not _bypass()
        if not listed:
            return app_unsaid_not_run(call["wire"], app, words, asks)
        # INT36F (b2p-41 on the first wording: «el bloc de notas» → app_close Notepad held, and the model, told so, left
        # it open 11 of 20, «no lo cerré porque no encontré la aplicación exacta»): closing, a name the person said for
        # the same application (app_aliases.v1.json) is that application said.
        if name in CLOSE_OPS and _alias_said(app, _words(shown), seen):
            return ""
        if name in CLOSE_OPS and self._same_app(turn, app, words):
            return ""
        if name in CLOSE_OPS:
            return app_unclosed_not_run(call["wire"], app, words)
        return app_unsaid_not_run(call["wire"], app, words, asks)

    @staticmethod
    def _spoken(text: Any) -> str:
        """A text as words between spaces, folded, with no signs: how a title is looked for in what the person said."""
        return " " + " ".join(re.findall(r"\w+", _fold(str(text or "")))) + " "

    def _resolved_windows(self, turn: dict[str, Any]) -> list[dict[str, Any]]:
        """The windows the window_resolve results of this turn listed, each with its windowId, program, title, state and
        whether it is in front; one window listed twice is the later listing."""
        issued: dict[Any, Any] = {}
        listed: dict[Any, dict[str, Any]] = {}
        for message in turn["conv"]:
            for earlier in message.get("tool_calls") or []:
                if isinstance(earlier, dict):
                    issued[earlier.get("id")] = (earlier.get("function") or {}).get("name")
            wire = str(issued.get(message.get("tool_call_id")))
            if message.get("role") != "tool" or self.wire_to_op.get(wire, wire) not in ("window.resolve", "window_resolve"):
                continue
            try:
                node = json.loads(str(message.get("content") or "").split(TURN_FACTS, 1)[0])
            except json.JSONDecodeError:
                continue
            for window in (node.get("observed") if isinstance(node.get("observed"), dict) else node).get("windows") or []:
                if isinstance(window, dict) and window.get("windowId"):
                    listed[window["windowId"]] = window
        return list(listed.values())

    def _titled_resolves(self, turn: dict[str, Any]) -> list[list[dict[str, Any]]]:
        """The windows each window_resolve of this turn listed when what it asked for was no program of theirs (a title, a
        name of a document): the model looked for a window by what the person called it, and the result is that window."""
        issued: dict[Any, tuple[Any, Any]] = {}
        found: list[list[dict[str, Any]]] = []
        for message in turn["conv"]:
            for earlier in message.get("tool_calls") or []:
                if isinstance(earlier, dict):
                    function = earlier.get("function") or {}
                    issued[earlier.get("id")] = (function.get("name"), function.get("arguments"))
            wire, raw = issued.get(message.get("tool_call_id"), (None, None))
            wire = str(wire)
            if message.get("role") != "tool" or self.wire_to_op.get(wire, wire) not in ("window.resolve", "window_resolve"):
                continue
            try:
                asked = json.loads(raw) if isinstance(raw, str) else dict(raw or {})
                node = json.loads(str(message.get("content") or "").split(TURN_FACTS, 1)[0])
            except (json.JSONDecodeError, TypeError, ValueError):
                continue
            name = _fold(str(asked.get("applicationName") or asked.get("process") or ""))
            windows = [window for window in (node.get("observed") if isinstance(node.get("observed"), dict) else node).get(
                "windows") or [] if isinstance(window, dict) and window.get("windowId")]
            if name and windows and all(_fold(str(window.get("processName") or "")) != name for window in windows):
                found.append(windows)
        return found

    def _said_windows(self, turn: dict[str, Any], app: str) -> list[dict[str, Any]]:
        """The open windows the App says their words name (the turn's «named») whose whole title they said and whose program
        is a word of the appId: they named a window, not the application."""
        said = self._spoken(turn.get("said") or turn.get("text"))
        return [window for window in turn.get("named_windows") or []
                if isinstance(window, dict) and self._spoken(window.get("title")).strip() and self._spoken(window.get("title")) in said
                and self._spoken(window.get("process")).strip() and self._spoken(window.get("process")) in self._spoken(app)]

    def _close_gate(self, turn: dict[str, Any], name: str, call: dict[str, Any]) -> str:
        """The appId of an app_close by the application's name that aid «close_one» looks at; empty for any other call."""
        app = str(call["arguments"].get("appId") or "").strip()
        return app if name in CLOSE_OPS and not call["arguments"].get("windowId") and not turn.get("beat") \
            and _aid_on("close_one") else ""

    def _close_that_window(self, turn: dict[str, Any], name: str, call: dict[str, Any]) -> str:
        """Aid «close_one» (CONS1), first form: the windowId of the one window of this turn's window_resolve results that
        their words name by its whole title (the App's «named» list), or that the model's own look by a title (no program)
        found alone, for an app_close by the name of its program or by the title itself; empty, it goes on. The call then
        closes that window and no other, as the person said: narrower than the one the model wrote, never wider."""
        app = self._close_gate(turn, name, call)
        if not app:
            return ""
        titles = {self._spoken(window.get("title")) for window in self._said_windows(turn, app)}
        found = {window["windowId"] for window in self._resolved_windows(turn) if self._spoken(window.get("title")) in titles}
        if titles and len(found) == 1:
            return found.pop()
        # Or the one window the model's own look by a title found (not by the program): by the program's name it would close
        # every window of it.
        for windows in self._titled_resolves(turn)[-1:]:
            same = [window for window in windows if self._spoken(window.get("processName")).strip()
                    and self._spoken(window.get("processName")) in self._spoken(app)]
            if len(windows) == 1 and len(same) == 1:
                return str(same[0]["windowId"])
        return ""

    def _close_many(self, turn: dict[str, Any], name: str, call: dict[str, Any]) -> str:
        """Aid «close_one» (CONS1): the result that holds an app_close by appId when a window_resolve of this turn listed
        two or more windows of that application (their program, folded, is the appId); empty, it runs. Said once in a
        turn."""
        app = self._close_gate(turn, name, call)
        if not app or turn.get("many_told"):
            return ""
        same = [{key: window[key] for key in ("windowId", "title", "state", "foreground") if key in window}
                for window in self._resolved_windows(turn) if _fold(str(window.get("processName") or "")) == _fold(app)]
        return close_many_not_run(call["wire"], app, same) if len(same) >= 2 else ""

    def _close_named(self, turn: dict[str, Any], name: str, call: dict[str, Any]) -> str:
        """Aid «close_one» (CONS1), the second form: the result that holds an app_close by appId when their words say, whole,
        the title of an open window of that program (the App's «named» list); empty, it runs. Said up to three times in a
        turn: the model that calls again after the first (the same, or the program's name after a not found) is told
        again, and then it runs."""
        app = self._close_gate(turn, name, call)
        if not app or turn.get("named_told", 0) >= 3:
            return ""
        named = [{"title": window.get("title"), "process": window.get("process")} for window in self._said_windows(turn, app)]
        return close_named_not_run(call["wire"], self.wires.name("window.resolve"), app, named) if named else ""

    def _close_unnamed(self, turn: dict[str, Any], name: str, call: dict[str, Any]) -> bool:
        """CONS6 (VIVO35 31·A3: «cierra la ventana Administrator: Windows PowerShell» → window_resolve of «Símbolo del
        sistema», not found, and app_close {appId: "Símbolo del sistema"} ran with no card: a cmd.exe of another session,
        with no window, was asked to quit and did; «said_app» had let it by because BAXY's own question of an earlier turn,
        «¿Abro Símbolo del sistema?», showed the name). Whether an app_close by the application's name closes one the
        person's own words of this conversation do not name (names_app, the form compared: each word of the name, or
        another of its names), nor the window in front when they spoke: as an app_open nobody named (CONS1), the App holds
        it for their «sí» (NativeTurnLoop.HeldForTheYes), with no window to lose too. BAXY's words and the results do not
        name it for them, but for BAXY's last reply before their words, which they answer («¿Lo cierro?» → «sí»: REPC1, a
        second «sí» after the first); a close by windowId is of the window they meant (aid «close_one»). CONS6B (RVQ39 B1):
        not that reply once a close of this appId was held or refused (_close_held_before): it is the card's question."""
        if name not in CLOSE_OPS or call["arguments"].get("windowId") or turn.get("beat") or not _aid_on("said_app"):
            return False
        app = str(call["arguments"].get("appId") or "").strip()
        front = turn.get("in_front") or {}
        said = [(i, str(m.get("content") or "")) for i, m in enumerate(turn["conv"]) if m.get("role") == "user"
                and str(m.get("content") or "") and not str(m.get("content") or "").startswith("[")]
        theirs = [content for _, content in said]
        last = said[-1][0] if said else 0
        answered = "" if self._close_held_before(turn, app) else next(
            (str(m.get("content") or "") for m in reversed(turn["conv"][:last])
             if m.get("role") == "assistant" and str(m.get("content") or "").strip()), "")
        words = " ".join([*theirs, str(turn.get("said") or turn.get("text") or ""), str(front.get("title") or ""),
                          str(front.get("process") or ""), answered])
        return bool(app) and not names_app(app, words)

    def _title_unsaid(self, turn: dict[str, Any], name: str, call: dict[str, Any]) -> tuple[str, str]:
        """Aid «said_title» (APPB14, VIVOPC7 caso 43): the result that holds an office_document_create whose new document
        is not the person's by form, and the line that tells why; empty, it runs. With no text, the document is only its
        title: held when a word of it of three letters or more (or with a digit) is not alike any word of theirs in the
        conversation nor of BAXY's words just before their last ones (the form a reminder's text is held to, every word
        theirs). With text, held when neither its title nor its text holds one of those words (says_a_word_of, as a
        label). Words in another alphabet are not judged. Said once in a turn: the same after that goes on (CONF1, orden
        del propietario 30-11: unmarked; the App held it for their «sí» before)."""
        if name not in DOCUMENT_OPS or turn.get("beat") or not _aid_on("said_title"):
            return "", ""
        arguments = call["arguments"]
        title = str(arguments.get("title") or "").strip()
        given = arguments.get("paragraphs")
        paragraphs = [str(p) for p in given if isinstance(p, str) and p.strip()] if isinstance(given, list) else []
        conv = turn["conv"]
        own = [i for i, m in enumerate(conv) if m.get("role") == "user" and not str(m.get("content") or "").startswith("[")]
        answered = next((str(m.get("content") or "") for m in reversed(conv[:own[-1]] if own else [])
                         if m.get("role") == "assistant" and str(m.get("content") or "").strip()), "")
        theirs = " ".join([*(str(conv[i].get("content") or "") for i in own), str(turn.get("said") or turn.get("text") or ""),
                           answered])
        if not title or not _latin_only(title + " ".join(paragraphs) + theirs):
            return "", ""
        if paragraphs:
            if says_a_word_of(title + " " + " ".join(paragraphs), theirs):
                return "", ""
            return document_unsaid_not_run(call["wire"], title), DOCUMENT_UNSAID_REFUSED
        seen = set(_words(theirs).split())
        judged = [word for word in dict.fromkeys(re.findall(r"[^\W_]+", title))
                  if len(_fold(word)) >= 3 or any(ch.isdigit() for ch in word)]
        unsaid = [word for word in judged if not any(_alike(_fold(word), other) for other in seen)]
        wanted = [_fold(word) for word in judged]
        in_a_row = any(any(all(_alike(word, said[at + i]) for i, word in enumerate(wanted))
                           for at in range(len(said) - len(wanted) + 1))
                       for source in [*(str(conv[i].get("content") or "") for i in own),
                                      str(turn.get("said") or turn.get("text") or ""), answered]
                       for said in [[word for word in _words(source).split() if len(word) >= 3 or any(
                           ch.isdigit() for ch in word)]])
        if judged and not unsaid and not (in_a_row and TITLE_IN_A_ROW):
            # Every word of the title is theirs, not one after another: whether they gave it as the title is read apart
            # (TITLE_SAID_*).
            last = str(conv[own[-1]].get("content") or "") if own else str(turn.get("said") or turn.get("text") or "")
            read = turn.setdefault("title_read", {})
            if last not in read:
                read[last] = self._title_said(turn, last, answered)
            written = read[last]
            if written is None:
                return "", ""
            gave = set() if _words(written).split()[:1] == [TITLE_SAID_NONE] else {
                other for other in _words(written).split() if any(_alike(other, mine) for mine in seen)}
            unsaid = [word for word in judged if not any(_alike(_fold(word), other) for other in gave)]
            given_title: str | None = "" if _words(written).split()[:1] == [TITLE_SAID_NONE] else written
        else:
            given_title = None
        if not unsaid:
            return "", ""
        program = "Excel" if str(arguments.get("format") or "") == "xlsx" else "Word"
        # The call offered only for a program the list of installed applications holds: a name of it with that word.
        app = next((entry for entry in self._installed_names() if _fold(program) in _words(entry).split()), None)
        return (title_unsaid_not_run(call["wire"], self.wires.name("app.open"), title, unsaid, app, given_title),
                TITLE_UNSAID_REFUSED)

    def _close_held_before(self, turn: dict[str, Any], app: str) -> bool:
        """CONS6B (RVQ39 B1: the card's question «¿Cierro el Símbolo del sistema?» was BAXY's last reply, so the same
        app_close made again after their words, or after their «no», ran with no card). Whether this conversation has, for
        an app_close of this appId, a result held because their words did not name it (the App's cause app_not_named, the
        mind's application_not_named), or their refusal (declined_by_person: to that call, or to the card that held it, as
        the answer of confirm_pending or of the «No» pressed). The result's typed data, not their words: after it, only the
        card's «sí» runs that call, and that runs the call held, with none made again."""
        issued: dict[Any, tuple[Any, Any]] = {}
        held, waiting = _fold(app), ""
        for message in turn["conv"]:
            for earlier in message.get("tool_calls") or []:
                if isinstance(earlier, dict):
                    function = earlier.get("function") or {}
                    issued[earlier.get("id")] = (function.get("name"), function.get("arguments"))
            wire, raw = issued.get(message.get("tool_call_id"), (None, None))
            if message.get("role") != "tool":
                continue
            try:
                asked = json.loads(raw) if isinstance(raw, str) else dict(raw or {})
                node = json.loads(str(message.get("content") or "").split(TURN_FACTS, 1)[0])
            except (json.JSONDecodeError, TypeError, ValueError):
                continue
            if not isinstance(node, dict) or not isinstance(asked, dict):
                continue
            wire = str(wire)
            closing = _fold(str(asked.get("appId") or "")) if self.wire_to_op.get(wire, wire) in CLOSE_OPS else ""
            if closing == held and (node.get("cause") == "app_not_named" or node.get("error") == "application_not_named"):
                return True
            if node.get("error") == "declined_by_person" and (closing or waiting) == held:
                return True
            if node.get("status") == "needs_confirmation" and wire != CONFIRM["function"]["name"]:
                waiting = closing  # the call a card now asks about, which a «no» to that card refuses
        return False

    def _longer_app(self, turn: dict[str, Any], name: str, call: dict[str, Any]) -> tuple[str, str]:
        """Aid «said_app_whole» (APP8): the result that holds an app_open whose appId is a name of the installed list that
        the person's words of this turn hold whole, when the name they said, as the model writes it apart
        (APP_NAME_*), holds every word of that name and has words it has not («Paint 3D» for «Paint»); and the line
        that tells why. APP13: when the gate (APP9) says the words show the name with something glued to it and the
        question apart gets no answer, the call is held too (application_name_unchecked). Empty, it runs. Said once in
        a turn. APPB12 (VIVO43: «abre el bloc de notas» → «Notas rápidas», opened with no card): an installed name the
        turn's words hold only in part goes through the same gate and question (_name_not_said)."""
        if name not in ("app.open", "app_open") or turn.get("beat") or not _aid_on("said_app_whole"):
            return "", ""
        app = str(call["arguments"].get("appId") or "").strip()
        words = str(turn.get("said") or turn.get("text") or "")
        if not app or not words.strip() or not self._listed(app) or not _latin_only(app + words):
            return "", ""
        wanted = _words(app).split()
        seen = set(_words(words).split())
        if not wanted:
            return "", ""
        if not all(any(_alike(word, other) for other in seen) for word in wanted):
            return self._name_not_said(turn, call, app, words, wanted, seen)
        if turn.get("app_whole_told"):
            return "", ""
        glued = _name_glued_words(app, words)
        if glued is None:  # APP9: said as the installed name, it opens as before, no question
            return "", ""
        read = turn.setdefault("app_name_read", {})
        if words not in read:  # asked once per words of the turn, not once per call
            read[words] = self._name_said(turn, words)
        written = read[words]
        folded = _words(written).split()
        if not folded or not _latin_only(written) \
                or not all(any(_alike(word, other) for other in folded) for word in wanted):
            return app_unchecked_not_run(call["wire"], app, glued), APP_UNCHECKED_REFUSED
        extra = [word for word in re.findall(r"[^\W_]+", written)
                 if not any(_alike(_fold(word), other) for other in wanted)]
        if not extra or not all(any(_alike(_fold(word), other) for other in seen) for word in extra):
            return "", ""  # I181 (C1 de RVL37): words of more nobody said in the turn are not the person's; it runs as before
        listed_as = next((entry for entry in self._installed_names() if _words(entry) == _words(written)), "")
        return app_longer_not_run(call["wire"], app, " ".join(written.split()), extra, listed_as), APP_LONGER_REFUSED

    def _name_not_said(self, turn: dict[str, Any], call: dict[str, Any], app: str, words: str, wanted: list[str],
                       seen: set[str]) -> tuple[str, str]:
        """APPB12 (VIVO43 A2a: in a PC with no Notepad, «abre el bloc de notas» → app_open «Notas rápidas», an application
        with the owner's data, opened with no card: «said_app» let it by, «notas» was said). The installed name the
        turn's words hold only in part: when none of the person's names for that application is said
        (app_aliases.v1.json) and the gate (APP9, reaching past a small word) shows that part with something glued to it,
        the model writes apart the name said (APP_NAME_*), as for «Paint 3D». When that name has a word of content the
        installed one has not and the person said it, the call is not the one they named: another installed application
        named that way goes back as data, to be called by its name; with none, the call goes on (CONF1, orden del
        propietario 30-11: abrir va directo en Normal; it was marked for the App to hold for their «sí»). A word of content is a form: four letters or more, a digit, or three letters that are a word of an
        installed name written there in capitals («VLC», APPB12C) or that the person wrote in capitals («PDF»); «de»,
        «la», «del» or «app» are not, though «Editor del Registro» or «Xbox app» is installed (a limit: three lowercase
        letters of no installed name, «grabadora de voz», «lector de pdf», are not either). A name of which nothing was
        said (said_app's) or the whole (APP8's) does not come here; nor one said with no verb before it («Bloc de
        notas.», «Baxi, bloc de notas»: the gate takes a clause's first word for the verb's place, a limit). Both
        limits are in documentacion/APLAZADOS.md and fixed by tests. Empty, it runs."""
        part = [word for word in wanted if len(word) >= 3 and any(_alike(word, other) for other in seen)]
        if not part or _alias_said(app, _words(words), seen, alike=False):
            return "", ""
        glued = _name_glued_words(" ".join(part), words, reach=True)
        if glued is None:  # «abre Epic» for «Epic Games Launcher»: said as a piece of the installed name, no question
            return "", ""
        read = turn.setdefault("app_name_read", {})
        if words not in read:
            read[words] = self._name_said(turn, words)
        written = read[words]
        if not _words(written).strip() or not _latin_only(written):
            if turn.get("app_whole_told"):
                return "", ""
            turn["app_whole_told"] = True
            return app_unchecked_not_run(call["wire"], app, glued), APP_UNCHECKED_REFUSED
        # APPB12C: a three-letter word of an installed name counts only written there in capitals («VLC», «OBS»): «del»
        # of «Editor del Registro» or «app» of «Xbox app» are small words, as for what the person writes («PDF»).
        named = {_fold(word) for entry in self._installed_names() for word in re.findall(r"[^\W_]+", entry)
                 if len(word) != 3 or word.isupper()}
        capitals = {word for word in re.findall(r"[^\W_]+", words) if len(word) >= 2 and word.isupper()}
        extra = [word for word in re.findall(r"[^\W_]+", written)
                 if (sum(ch.isalpha() for ch in word) >= 4 or any(ch.isdigit() for ch in word)
                     or (len(word) == 3 and (_fold(word) in named or word in capitals)))
                 and not any(_alike(_fold(word), other) for other in wanted)
                 and any(_alike(_fold(word), other) for other in seen)]
        if not extra:
            return "", ""
        # What the card and the result say they said is only theirs: the run of the written words they said that holds
        # the first word of content the installed name lacks, without small words at its ends («Bloc de notas» of «Bloc
        # de notas de Windows»).
        tokens = list(re.finditer(r"[^\W_]+", written))
        theirs = [any(_alike(_fold(t.group()), other) for other in seen) for t in tokens]
        first = next(i for i, t in enumerate(tokens) if t.group() == extra[0] and theirs[i])
        start, end = first, first
        while start > 0 and theirs[start - 1]:
            start -= 1
        while end + 1 < len(tokens) and theirs[end + 1]:
            end += 1

        def edge(t: re.Match) -> bool:
            return len(t.group()) <= 3 and t.group() not in extra and not any(_alike(_fold(t.group()), w) for w in wanted)

        while start < first and edge(tokens[start]):
            start += 1
        while end > first and edge(tokens[end]):
            end -= 1
        said = " ".join(written[tokens[start].start():tokens[end].end()].split())
        listed_as = next((entry for entry in self._installed_names() if _words(entry) != _words(app) and (
            _words(entry) == _words(said) or _alias_said(entry, _words(said), set(), alike=False))), "")
        if listed_as:  # every time: the card would say that no installed application has that name
            turn["app_whole_told"] = True
            return app_longer_not_run(call["wire"], app, said, extra, listed_as), APP_LONGER_REFUSED
        return "", ""

    def _listed_as(self, app: str) -> list[str]:
        """APPB18: the names of the installed list that app_aliases.v1.json gives the same application as ``app``, a name
        outside the list («Notepad» → «Bloc de notas»; SETT1B: «Settings» → «Configuración», by the names of app_places.v1.json
        too): what the core opens it as, as far as the data tell."""
        # revisión: a program's file name is its name («notepad.exe» is «notepad»)
        bare = re.sub(r" exe $", " ", _words(app))
        group = LISTED_APPLICATION_NAMES.get(re.sub(r"^ (?:el|la|los|las) ", " ", bare)) or frozenset()
        return [name for name in self._installed_names()
                if re.sub(r"^ (?:el|la|los|las) ", " ", _words(name)) in group]

    def _installed_names(self) -> list[str]:
        """The names of the list configure put in the description of app_open, as written there."""
        marker = "Installed applications (use one of these names as appId): "
        for tool in self.tools:
            description = str(tool["function"].get("description") or "")
            if tool["function"]["name"] != "app_open" or marker not in description:
                continue
            tail = re.split(r"\.(?: |$)", description.split(marker, 1)[1], maxsplit=1)[0]
            return [entry.strip() for entry in tail.split(";") if entry.strip()]
        return []

    def _name_said(self, turn: dict[str, Any], words: str) -> str:
        """APP8: the name of the application the person's words ask to open, written apart by the model (as DIAX16
        asks the one to close); unreadable is empty."""
        started = time.perf_counter()
        body = {"messages": [{"role": "system", "content": APP_NAME_SYSTEM},
                             {"role": "user", "content": APP_NAME_NOTE.format(said=" ".join(words.split()))}],
                "max_tokens": 24, "chat_template_kwargs": {"enable_thinking": False},
                "temperature": 0.0, "top_p": 0.8, "top_k": 20, "min_p": 0.0, "seed": self.seed}
        reply, failure, read = None, None, ""
        try:
            reply = self.server.ask_apart(body)
            read = str(reply["choices"][0]["message"].get("content") or "").strip()
        except (urllib.error.URLError, OSError, KeyError, IndexError, TypeError, ValueError) as error:
            failure = type(error).__name__
            # APP13: a question that spent the request's window leaves none to the decision that reads its held call.
            new_window = getattr(self.server, "new_window", None)
            if new_window is not None:
                new_window()
        read = (read.splitlines() or [""])[0].strip(" «»\"'“”.,;:¿?¡!")
        self._log("turn.app_name", started, reply, text=None if turn.get("private") else turn["text"],
                  kind="app_name", operation=None, arguments=None, content=None,
                  **({"failure": failure or "unreadable"} if not read else {}))
        return read

    def _title_said(self, turn: dict[str, Any], words: str, asked: str) -> str | None:
        """APPB14: the title the person gave the new document, written apart by the model (TITLE_SAID_*, as _name_said
        writes the name of an application); «NINGUNO» when they gave none; None when the question got no answer."""
        started = time.perf_counter()
        note = TITLE_SAID_NOTE.format(said=" ".join(words.split()),
                                      asked=TITLE_SAID_ASKED.format(asked=" ".join(asked.split())) if asked.strip() else "")
        body = {"messages": [{"role": "system", "content": TITLE_SAID_SYSTEM}, {"role": "user", "content": note}],
                "max_tokens": 32, "chat_template_kwargs": {"enable_thinking": False},
                "temperature": 0.0, "top_p": 0.8, "top_k": 20, "min_p": 0.0, "seed": self.seed}
        reply, failure, read = None, None, ""
        try:
            reply = self.server.ask_apart(body)
            read = str(reply["choices"][0]["message"].get("content") or "").strip()
        except (urllib.error.URLError, OSError, KeyError, IndexError, TypeError, ValueError) as error:
            failure = type(error).__name__
            new_window = getattr(self.server, "new_window", None)
            if new_window is not None:
                new_window()
        read = (read.splitlines() or [""])[0].strip(" «»\"'“”.,;:¿?¡!")
        self._log("turn.title_said", started, reply, text=None if turn.get("private") else turn["text"],
                  kind="title_said", operation=None, arguments=None, content=None,
                  **({"failure": failure or "unreadable"} if not read else {}))
        return read or None

    def _store_said(self, turn: dict[str, Any], name: str, call: dict[str, Any]) -> str:
        """Aid «said_store»: the result that holds a game_store_search or game_store_page in a turn whose words name
        another launcher's store and not the operations' own; empty, it runs. Said once in a turn, and only when
        app_open is in the catalog and that launcher declares the place."""
        op = name if "." in name else self.wire_to_op.get(name, operation_of(name))
        open_wire = self.wires.name("app.open")
        if op not in STORE_PLACES or turn.get("beat") or turn.get("store_told") or not _aid_on("said_store")                 or open_wire not in self.wire_to_op:
            return ""
        said = str(turn.get("said") or turn.get("text") or "")
        if OWN_STORE and f" {OWN_STORE} " in _words(said):
            return ""
        argument = "query" if op == "game.store.search" else "title"
        value = str(call["arguments"].get(argument) or "").strip()
        for store, (application, places) in OTHER_STORES.items():
            if _named_beyond(store, said, value) and STORE_PLACES[op] in places and value:
                return store_said_not_run(call["wire"], store, open_wire, {
                    "appId": application, "place": STORE_PLACES[op], "placeValue": value, "foreground": True,
                    "forControl": True}, op == "game.store.search")
        return ""

    def _same_app(self, turn: dict[str, Any], app: str, words: str) -> bool:
        """INT36G (cn-18): whether the model, asked apart in a closed question (SAME_APP_*), reads «app» as an
        application the person's words name, in another language or by another name; unreadable is no."""
        started = time.perf_counter()
        body = {"messages": [{"role": "system", "content": SAME_APP_SYSTEM},
                             {"role": "user", "content": SAME_APP_NOTE.format(said=" ".join(words.split()), app=app)}],
                "max_tokens": 2, "grammar": SAME_APP_GRAMMAR, "chat_template_kwargs": {"enable_thinking": False},
                "temperature": 0.0, "top_p": 0.8, "top_k": 20, "min_p": 0.0, "seed": self.seed}
        reply, failure, read = None, None, ""
        try:
            reply = self.server.ask_apart(body)
            read = str(reply["choices"][0]["message"].get("content") or "").strip()
        except (urllib.error.URLError, OSError, KeyError, IndexError, TypeError, ValueError) as error:
            failure = type(error).__name__
        kind = closed_word(read, ("yes", "no"))
        self._log("turn.same_app", started, reply, text=None if turn.get("private") else turn["text"],
                  kind=kind, operation=None, arguments={"appId": app}, content=None,
                  **({"failure": failure or "unreadable"} if kind is None else {}))
        return kind == "yes"

    def _power_on_again(self, turn: dict[str, Any], name: str, call: dict[str, Any]) -> bool:
        """Aid «power_on_again» (DIAX5): whether this system_power shutdown is held because the model, asked apart in a
        closed question (POWER_AGAIN_*) on the person's words of the turn (and, when BAXY's last words asked them
        something, their turn before and that question), reads them as asking a restart. Once in a turn; unreadable is
        a shutdown."""
        if name not in ("system.power", "system_power") or turn.get("beat") or turn.get("power_again_told") \
                or call["arguments"].get("action") != "shutdown" \
                or self.risk.get(call["wire"]) == "read_only" or not _aid_on("power_on_again"):
            return False
        words, baxy, before = Mind._exchange(turn)
        lead = POWER_AGAIN_BEFORE.format(before=" ".join(before.split()), baxy=" ".join(baxy.split())) \
            if before and "?" in baxy else ""
        started = time.perf_counter()
        body = {"messages": [{"role": "system", "content": POWER_AGAIN_SYSTEM},
                             {"role": "user", "content": POWER_AGAIN_NOTE.format(before=lead, said=" ".join(words.split()))}],
                "max_tokens": 4, "grammar": POWER_AGAIN_GRAMMAR, "chat_template_kwargs": {"enable_thinking": False},
                "temperature": 0.0, "top_p": 0.8, "top_k": 20, "min_p": 0.0, "seed": self.seed}
        reply, failure, read = None, None, ""
        try:
            reply = self.server.ask_apart(body)
            read = str(reply["choices"][0]["message"].get("content") or "").strip()
        except (urllib.error.URLError, OSError, KeyError, IndexError, TypeError, ValueError) as error:
            failure = type(error).__name__
        kind = closed_word(read, ("apagar", "reiniciar"))
        self._log("turn.power_again", started, reply, text=None if turn.get("private") else turn["text"],
                  kind=kind, operation=None, arguments=None, content=None,
                  **({"failure": failure or "unreadable"} if kind is None else {}))
        return kind == "reiniciar"

    def _unsaid_process(self, turn: dict[str, Any], name: str, call: dict[str, Any]) -> str:
        """Aid «said_process» (DIAX5): the result that holds a system_process_terminate_named whose program neither the
        person's words of the conversation, BAXY's own nor any of its results show, not even alike in spelling or by
        another of its names, and that the model, asked apart (_same_app), does not read as one their words name;
        empty, it runs. Every such call of the turn."""
        if name not in TERMINATE_OPS or turn.get("beat") or not _aid_on("said_process"):
            return ""
        written = str(call["arguments"].get("name") or "").strip()
        program = re.sub(r"\.exe$", "", written, flags=re.IGNORECASE)
        words = str(turn.get("said") or turn.get("text") or "")
        shown = " ".join([str(m.get("content") or "") for m in turn["conv"] if m.get("role") in ("user", "assistant")
                          and not str(m.get("content") or "").startswith("[")]
                         + [str(m.get("content") or "") for m in turn["conv"] if m.get("role") == "tool"
                            and not str(m.get("content") or "").startswith(NOT_RUN_MARK)]
                         + [words])
        if not _words(program).strip() or not words.strip() or not _latin_only(program + shown) \
                or names_app(program, shown) or self._same_app(turn, program, words):
            return ""
        return process_unsaid_not_run(call["wire"], written, words, turn.get("front") or "")

    def _scope_op(self, name: str) -> str:
        """The operation of a wire or operation name, as SCOPE_NOTES keys it (a wire the catalog does not map is its
        operation with dots, as both forms of TERMINATE_OPS)."""
        return self.wire_to_op.get(name) or name.replace("_", ".")

    def _scope_unsaid(self, turn: dict[str, Any], name: str, call: dict[str, Any]) -> bool:
        """Aid «said_scope» (DIAX16): whether this window_close_all or game_install_cancel_active is held because the
        model, asked apart in a closed question (SCOPE_*) on the person's words of the turn (and, when BAXY's last words
        asked them something, their turn before and that question), reads them as asking to close one application.
        Asked once in a turn, its reading kept for the calls after it; unreadable runs as written."""
        op = self._scope_op(name)
        if op not in SCOPE_NOTES or turn.get("beat") or not _aid_on("said_scope"):
            return False
        if "scope_read" not in turn:
            whole, what = SCOPE_NOTES[op]
            words, baxy, before = Mind._exchange(turn)
            lead = POWER_AGAIN_BEFORE.format(before=" ".join(before.split()), baxy=" ".join(baxy.split())) \
                if before and "?" in baxy else ""
            started = time.perf_counter()
            body = {"messages": [{"role": "system", "content": SCOPE_SYSTEM.format(w=whole)},
                                 {"role": "user", "content": SCOPE_NOTE.format(before=lead, said=" ".join(words.split()),
                                                                               what=what, w=whole)}],
                    "max_tokens": 8, "grammar": f'root ::= "{whole}" | [^\\n]{{1,30}}',
                    "chat_template_kwargs": {"enable_thinking": False},
                    "temperature": 0.0, "top_p": 0.8, "top_k": 20, "min_p": 0.0, "seed": self.seed}
            reply, failure, read = None, None, ""
            try:
                reply = self.server.ask_apart(body)
                read = str(reply["choices"][0]["message"].get("content") or "").strip()
            except (urllib.error.URLError, OSError, KeyError, IndexError, TypeError, ValueError) as error:
                failure = type(error).__name__
            # The call's word, or an application's name written in its place; nothing written is unreadable.
            kind = None if not _words(read).strip() else "reach" if _words(read).split()[0] == whole else "application"
            self._log("turn.scope", started, reply, text=None if turn.get("private") else turn["text"],
                      kind=kind, operation=op, arguments=None, content=None,
                      **({"failure": failure or "unreadable"} if kind is None else {}))
            turn["scope_read"] = (op, kind == "application")
        read_op, held = turn["scope_read"]
        return held and read_op == op

    def _ring_days(self, turn: dict[str, Any], name: str, call: dict[str, Any]) -> str:
        """Aid «said_days» (RUT16): the result that holds a schedule.alarms create that rings on days other than the
        days of the week the person's words of the turn name (ring_days_not_run); empty, it runs. Said once in a
        turn."""
        arguments = call["arguments"]
        if name not in (RING_TOOL, "schedule_alarms") or arguments.get("action") != "create" or turn.get("beat") \
                or not _aid_on("said_days"):
            return ""
        told = bool(turn.get("days_told"))
        words = routine_guide._time_words(str(turn.get("said") or turn.get("text") or ""))
        named = routine_fill._days_said(words)
        # ALAR5 (E11/E16 of VIVOE2; R4/R7 of VIVO8): a daily call, one day named once (not every week), that first rings on
        # another day than that one. «Diario» is in DAILY, so a reminder asked as «diario a partir del lunes» was never
        # held here and the 4B's own date went out (Tuesday or Sunday for Monday, said as «a partir del lunes»).
        # Form only: the dates are data, held once per turn; the same call again does not run (ring_start_again), one
        # that first rings on the day said does (ALAR6). FIX168 (A1 of RVL35): only when the words tie that day to a start
        # («a partir del lunes») or an end («hasta el viernes») of the call; a day said inside what is to be remembered
        # («…sacar la basura, que el jueves pasa el camión») or after «hoy» is no start, and the call runs as the person
        # asked it (every day), as it did before ALAR5.
        if len(named) == 1 and arguments.get("recurrence") == "daily" and not routine_fill._weekly(words) \
                and named == routine_fill._tied_days(words):
            first = self._ring_due(arguments)
            if first is not None and first.weekday() not in named:
                return (ring_start_again if told else ring_start_not_run)(named, first, self._today())
        if not named or routine_fill._anywhere(words, routine_guide.DAILY):
            return ""
        recurrence, due = arguments.get("recurrence"), None
        if recurrence is None:
            if any(when.offset is not None for when, _ in routine_fill._times([" ".join(words)], [])):
                return ""   # «mañana», «hoy»: the day is the one they said, whatever days they name besides
            due = self._ring_due(arguments)
            # ALAR3 (R1 of VIVO8, «recuérdame el jueves a esta misma hora que el sábado a las 8 de la noche…» said on
            # Friday at 20:42: `at` «20:42» with no date rang on Saturday, the day of what is to be remembered, and the
            # 4B said «el jueves», 6 of 10): with two or more days said once, a call that writes no date rings on
            # whichever of them its clock comes first, not on one it chose. Held every time, with the dates as data.
            # Only `at` as a clock alone that comes next on another day than today: minutes from now are a moment the
            # call fixed, and a clock still to come today rings on the day the request was said.
            # RVA4 (A1): a span («del lunes al viernes», «from Monday to Friday») is no set of days said once
            undated = (due is not None and len(named) > 1 and not routine_fill._weekly(words)
                       and not routine_fill._spans(words)
                       and re.fullmatch(r"\d{1,2}:\d{2}", str(arguments.get("at") or "").strip()) is not None
                       and due.date() != self._today())
            if told:
                return ring_undated_again(named) if undated else ""
            # DIAX20: once on a day they name is theirs only when their words say that day once («el lunes»), not
            # every week («todos los lunes»: the 4B wrote the next Monday and said «cada lunes», or one per Monday).
            if due is None or due.weekday() in named and not routine_fill._weekly(words) and not undated:
                return ""
            if undated and due.weekday() in named:
                return ring_undated_not_run(named, due, self._today())
        elif recurrence not in ("daily", "hourly") or len(named) == 7 \
                or (recurrence == "hourly" and routine_fill.says_every_length(" ".join(words))):
            return ""   # VIVA3 (A2 of RVL23): an hourly call on days named is held unless the words say «cada hora»
        # I173 (ho-03 of I172, «recuérdame el jueves a esta misma hora que el sábado a las 8…» at 21:15): the first call
        # rang today and was held; the 4B then made a daily call, which ran because the hold was told once. Days said
        # once («el jueves») and a call that rings every day do not match, as days said as every week do not (VIVA2):
        # only words that say something comes back («cada mañana», «todas las noches») leave the daily call its «once».
        weekly = routine_fill._weekly(words)
        # I174 (A1 of RVL30, «ponme una alarma diaria a las 7 a partir del lunes» → at 2026-11-23T07:00, daily): held
        # always, the alarm asked was never set. With one day named once, a daily call rings on that day as on every
        # other: it is held once with cand-157's own result, and the same call again runs (the model decides). Measured
        # (I174, ×10, 9281, 4 phrases of RVL30 and 4 held-out): with other wordings of that result («first on <day>», no
        # «do not say every day», «N days before <day>») the 4B rewrote the call without a date and said «empezando el
        # lunes» of one that started on Saturday: 2-6 false answers and 1-10 effects that cand-157 did not have. With
        # two or more days named once (ho-03 and hx
        # of I173: Thursday and Saturday, a daily call from today) a daily call rings between them on days none names,
        # and with days said as every week (T13) it is a routine: still held every time. Measured (I174, ×10, 9281):
        # holding every time also a daily call that starts before the one day named («de lunes en adelante» → 06:30,
        # daily, from Saturday) left the alarm asked unset 10 of 10 where cand-157 set it 10 of 10.
        start = self._ring_due(arguments) if recurrence == "daily" else None
        from_day = not weekly and len(named) == 1
        every_day = recurrence == "hourly" or (recurrence == "daily" and (weekly or not (
            from_day or routine_fill.says_a_repeat(words))))
        if told and not every_day:
            return ""   # said once in a turn, but for a call that rings every day or hour against the days said
        twice = routine_fill._twice_in(words)
        clock = str(arguments.get("at") or "")[-5:]
        twice = twice if twice and twice.isdigit() and clock in (f"{int(twice):02}:{int(twice):02}",
                                                                 f"{int(twice)}:{int(twice):02}") else ""
        routines = self.wires.name("baxy.routines") if "baxy.routines" in self.wire_to_op.values() else ""
        if told:
            return ring_days_again(named, routines, weekly)
        return ring_days_not_run(named, due, self._today(), routines, twice, every_day, recurrence == "hourly",
                                 weekly, start)

    def _routine_nothing_at(self, turn: dict[str, Any], wire: str, arguments: Any, observation: str) -> str:
        """Aid «said_routine» (RUT18, RUT19): beside the result of a calendar read with no event starting at a clock
        written in the person's words (H:MM), or of a schedule.alarms cancel that found no alarm nor reminder, the routine
        of theirs at that clock, or whose words they wrote (two of four letters or more), and the tool that changes it;
        nothing otherwise (any other call, an object found there, no routine). The call ran as the model made it."""
        op = self.wire_to_op.get(wire)
        if op not in ("calendar.event.list", RING_TOOL) or turn.get("beat") or not _aid_on("said_routine") \
                or "baxy.routines" not in self.wire_to_op.values():
            return ""
        try:
            facts, asked = json.loads(observation), json.loads(arguments or "{}")
        except json.JSONDecodeError:
            return ""
        if not isinstance(facts, dict) or not isinstance(asked, dict):
            return ""
        words = str(turn.get("said") or turn.get("text") or "")
        written = {f"{int(hour):02d}:{minute}" for hour, minute in CLOCK_WRITTEN.findall(words)}
        if op == RING_TOOL:
            # a cancel that found nothing (WindowsScheduledNotificationAdapter: notification_clock_not_found and the
            # like); one that cancelled, or any other action, is the INT36G list (_routines_beside)
            if asked.get("action") != "cancel" or facts.get("status") != "failed" \
                    or not str(facts.get("error") or "").endswith("_not_found"):
                return ""
            nothing = ""
        else:
            shown = facts.get("observed") if isinstance(facts.get("observed"), dict) else {}
            events = shown.get("events") if isinstance(shown.get("events"), list) else None
            if facts.get("status") != "completed" or events is None:
                return ""
            # MicrosoftAccountAdapter.WriteHourHere writes «dddd yyyy-MM-dd HH:mm»; an ISO time reads alike
            starts = {f"{int(hour):02d}:{minute}" for event in events if isinstance(event, dict)
                      for hour, minute in EVENT_CLOCK.findall(str(event.get("startLocal") or ""))[:1]}
            written -= starts
            if not written:
                return ""
            nothing = ROUTINE_NOTHING_CALENDAR.format(clock=", ".join(sorted(written)))
        seen = set(_words(words).split())
        lang = routine_guide.lang_of(self.lang)
        there = []
        for routine in self.routines or []:
            trigger = routine.get("trigger") if isinstance(routine, dict) else None
            if not isinstance(trigger, dict) or not trigger.get("at"):
                continue
            named, item = routine_guide._named(routine), routine_guide._item(routine, lang)
            if trigger["at"] in written:
                there.append(ROUTINE_THERE_CLOCK.format(clock=trigger["at"], name=named, item=item))
                continue
            if op != RING_TOOL:
                continue  # a calendar read is told only of the clock it read
            says = " ".join(str(step.get("say")) for step in routine.get("steps") or []
                            if isinstance(step, dict) and step.get("say"))
            long = list(dict.fromkeys(w for w in _words(says).split() if len(w) >= ROUTINE_SAID_LETTERS))
            shared = [w for w in long if w in seen]
            if len(shared) >= ROUTINE_SAID_TEXT_WORDS:
                there.append(ROUTINE_THERE_WORDS.format(words=", ".join(f"«{w}»" for w in shared), name=named,
                                                        item=item))
        if not there:
            return ""
        return nothing + "".join(there[:routine_fill.MOST_HAVE]) + ROUTINE_THERE_TOOL.format(
            tool=self.wires.name("baxy.routines"))

    def _ring_due(self, arguments: dict[str, Any]) -> _dt.datetime | None:
        """When a schedule.alarms create rings, as the App reads its time (WindowsScheduledNotificationAdapter.TryDue:
        minutes or seconds from now, a local clock time the next time it comes, or a local date and time); None when
        it cannot be read here."""
        now = self._now().replace(tzinfo=None, second=0, microsecond=0)
        minutes, seconds = arguments.get("inMinutes"), arguments.get("inSeconds")
        if isinstance(minutes, int) or isinstance(seconds, int):
            return now + _dt.timedelta(minutes=minutes if isinstance(minutes, int) else 0,
                                       seconds=seconds if isinstance(seconds, int) else 0)
        at = str(arguments.get("at") or "").strip()
        clock = re.fullmatch(r"(\d{1,2}):(\d{2})", at)
        dated = re.fullmatch(r"(\d{4}-\d{2}-\d{2})[Tt ](\d{1,2}):(\d{2})(?::\d{2})?", at)
        try:
            if clock:
                due = now.replace(hour=int(clock.group(1)), minute=int(clock.group(2)))
                return due if due > now else due + _dt.timedelta(days=1)
            if dated:
                return _dt.datetime.fromisoformat(f"{dated.group(1)}T{int(dated.group(2)):02}:{dated.group(3)}")
        except ValueError:
            return None
        return None

    # Encargo A11 (R18 en la flota, diag-6f20): the calls whose «url» _cut_address weighs, by operation and by wire
    # name (a mind with no catalog yet knows only the wire).
    ADDRESS_OPS = ("web.fetch", "browser.navigate", "browser.navigate.named",
                   "web_fetch", "browser_navigate_set", "browser_navigate_named")

    def _cut_address(self, turn: dict[str, Any], call: dict[str, Any]) -> dict[str, Any] | None:
        """A web.fetch whose address ends in «…» or «...» is an address cut where it was copied, not one that exists
        (A7: every web.fetch of «el último Mundial» answered web_fetch_status_404 with «https://…/argentina-vs-espana-la-...»).
        Encargo A11 (R18, diag-6f20): an address with «›» is the form a results page writes under a result's
        title («host › section › section»: the breadcrumb of Google's and DuckDuckGo's pages), copied from the page
        read; it is no address (with its spaces it is not even a URI: RFC 3986) and the fetch failed or waited for
        the person's «sí» on a host nobody gave. The same holds for an address opened in the browser. «…» anywhere
        in it is a cut too.
        Only its form is compared: with the address expanded (a short reference put back), the call is held back
        before it goes out, and the model is told which address of this turn's results begins the same way (the first
        one, in the order the results came), else what the form is. None: it goes."""
        if self.wire_to_op.get(call["wire"], call["wire"]) not in self.ADDRESS_OPS:
            return None
        given = self._expand(call["arguments"].get("url"))
        if not isinstance(given, str):
            return None
        given = given.strip()
        shown = "›" in given
        if shown:
            stem = re.sub(r"\s*›\s*", "/", given).split("…", 1)[0]
        elif "…" in given:
            stem = given.split("…", 1)[0]
        elif given.endswith("..."):
            stem = given.removesuffix("...")
        else:
            return None
        stem = stem.rstrip("./ ")

        def bare(url: str) -> str:
            return re.sub(r"^(https?://)?(www\.)?", "", url.strip(), flags=re.IGNORECASE)

        whole: str | None = None
        for receipt in turn.get("receipts") or []:
            try:
                found = json.loads(receipt.get("observation") or "")
            except (json.JSONDecodeError, TypeError):
                continue
            urls: list[str] = []

            def collect(node: Any) -> None:
                if isinstance(node, dict):
                    for key, value in node.items():
                        if key == "url" and isinstance(value, str):
                            urls.append(value)
                        else:
                            collect(value)
                elif isinstance(node, list):
                    for value in node:
                        collect(value)

            collect(found)
            whole = next((u for u in urls if bare(stem) and bare(u).startswith(bare(stem)) and bare(u) != bare(stem)),
                         None)
            if whole:
                break
        return {"url": given, "whole": whole, "shown": shown}

    def _cut_address_back(self, request_id: Any, turn: dict[str, Any], call: dict[str, Any], reply: dict | None,
                          stage: str, started: float, cut: dict[str, Any]) -> dict[str, Any]:
        """The held-back call of _cut_address goes back to the model as a failure before any request, with the
        whole address as its next when a result of the turn gives it; calls queued behind it do not run."""
        observed: dict[str, Any] = {"url": cut["url"]}
        fetch = call["wire"] == "web_fetch"
        if cut["whole"]:
            observed["next"] = (f'{call["wire"]} {json.dumps({"url": cut["whole"]}, ensure_ascii=False)} '
                                f'{"reads" if fetch else "opens"} the page: that is the whole address of the result '
                                "this one begins like")
        elif cut["shown"]:
            observed["next"] = ("an address written with «›» is how a results page shows where a result is (its "
                                "site › its sections), not an address: the result is opened from the page by its "
                                "title, or a whole address is copied from a result's url")
        else:
            observed["next"] = ("an address ending in «…» or «...» was cut where it was copied; copy a whole address "
                                "from a result of web_search, or search again for the page")
        error = ("url_display_form" if cut["shown"] else "web_fetch_url_truncated" if fetch else "url_truncated")
        told = json.dumps({"status": "failed", "error": error, "observed": observed},
                          ensure_ascii=False, separators=(",", ":"))
        done = turn.setdefault("done", [])
        done.append(_t("{0} → no se ejecutó: ").format(call['wire'])
                    + (_t("la dirección era la que muestra una página de resultados con «›»") if cut["shown"]
                       else _t("la dirección estaba cortada con «…»")))
        line = _said_once(done) if _aid_on("facts_once") else done
        for later in [call, *(turn.get("queue") or [])]:
            turn["conv"].append({"role": "tool", "tool_call_id": later["id"],
                                 "content": told + TURN_FACTS + "; ".join(line) + "]" if later is call else _not_run_after(later)})
            turn.setdefault("receipts", []).append({
                "op": self.wire_to_op.get(later["wire"], later["wire"]), "tool": later["wire"],
                "arguments": later["arguments"], "observation": told if later is call else _not_run_after(later),
                "outcome": GIST_NOT_RUN, "completed": False,
                "read": self.risk.get(later["wire"]) == "read_only"})
        turn["queue"], turn["awaiting"] = [], None
        private = bool(turn.get("private"))
        self._log(stage, started, reply, text=None if private else turn["text"], kind="cut_address",
                  operation=self.wire_to_op.get(call["wire"], call["wire"]),
                  arguments=None if private else call["arguments"], content=None)
        return self._next(request_id, "turn.continue", turn)

    @staticmethod
    def _exit_unnamed(turn: dict[str, Any], name: str) -> str | None:
        """Aid «exit_unnamed»: when this baxy_exit is held because neither the person's words of this turn nor those of
        their turn before name BAXY, those words before (empty without a turn before); None, it runs. Said once in a
        turn."""
        if name not in ("baxy.exit", "baxy_exit") or turn.get("beat") or turn.get("exit_told") \
                or not _aid_on("exit_unnamed"):
            return None
        theirs = [str(m.get("content") or "") for m in turn["conv"] if m.get("role") == "user"
                  and not str(m.get("content") or "").startswith("[")]
        before = theirs[-2] if len(theirs) > 1 else ""
        said = [str(turn.get("said") or turn.get("text") or ""), before]
        return None if any(_names_baxy(words) for words in said) else before

    def _power_unnamed(self, turn: dict[str, Any], name: str, call: dict[str, Any]) -> tuple[str, str] | None:
        """Aid «power_unnamed»: a system_power that shuts the computer down, restarts it or signs out (POWER_ENDS) in a
        turn where neither the person's words, BAXY's words before them nor the person's turn before name the computer
        or the session: their words and those before; None, it runs (and when the catalog says that tool only reads:
        test_mind_doubt_policy's stand-in). Every such call of the turn, not only the first (DIAX5)."""
        if name not in ("system.power", "system_power") or turn.get("beat") \
                or call["arguments"].get("action") not in POWER_ENDS \
                or self.risk.get(call["wire"]) == "read_only" or not _aid_on("power_unnamed"):
            return None
        words, baxy, before = Mind._exchange(turn)
        return None if any(_names_power(text) for text in (words, baxy, before)) else (words, before)

    @staticmethod
    def _exchange(turn: dict[str, Any]) -> tuple[str, str, str]:
        """The person's words of this turn, BAXY's words before them and the person's turn before (empty without one).
        POW1 (test_mind_review): an ask_user's question is BAXY's words and its answer a turn of the person's, as
        _said reads them; «¿Apago el PC o cierro la ventana?» → «el PC» was not seen, and «apágalo otra vez» was held."""
        theirs: list[str] = []  # the person's turns, in order
        baxy: list[list[str]] = [[]]  # BAXY's words after each of them (the first: before any)
        asked: dict[Any, str] = {}  # the ask_user calls of the last message with calls (ids repeat across turns)
        for message in turn["conv"]:
            content = str(message.get("content") or "")
            if message.get("role") == "user" and not content.startswith("["):
                theirs.append(content)
                baxy.append([])
            elif message.get("role") == "tool" and message.get("tool_call_id") in asked:
                theirs.append(content.split("\n[", 1)[0])  # the note after an answer is the harness's
                baxy.append([])
            elif message.get("role") == "assistant":
                baxy[-1].append(content)
                if message.get("tool_calls"):
                    asked = {}
                for call in message.get("tool_calls") or []:
                    if call["function"]["name"] == ASK_USER["function"]["name"]:
                        try:
                            question = json.loads(call["function"]["arguments"]).get("question")
                        except (json.JSONDecodeError, AttributeError):
                            question = None
                        asked[call.get("id")] = str(question or "")
                        baxy[-1].append(asked[call.get("id")])
        before = theirs[-2] if len(theirs) > 1 else ""
        said = baxy[-2] if theirs else baxy[-1]
        return str(turn.get("said") or turn.get("text") or ""), " ".join(said), before

    def _drop_engine_held(self) -> None:
        """DIAX6C (D6-5): a web_search held by «said_engine» in a turn already over leaves the conversation, its result
        and its call (the nearest before it with that id: ids may repeat); what ran and its receipts stay."""
        conv = [dict(m) for m in self.conversation]
        drop = set()
        for i, message in enumerate(conv):
            if message.get("role") != "tool" or not str(message.get("content") or "").startswith(ENGINE_HELD_START):
                continue
            drop.add(i)
            for asked in reversed(conv[:i]):
                calls = asked.get("tool_calls") or []
                if any(c.get("id") == message.get("tool_call_id") for c in calls):
                    at = max(n for n, c in enumerate(calls) if c.get("id") == message.get("tool_call_id"))
                    asked["tool_calls"] = calls[:at] + calls[at + 1:]
                    break
        if not drop:
            return
        self.conversation[:] = [m for n, m in enumerate(conv) if n not in drop
                                and not (m.get("role") == "assistant" and "tool_calls" in m and not m["tool_calls"]
                                         and not m.get("content"))]

    def _engine_said(self, turn: dict[str, Any], name: str, call: dict[str, Any]) -> str | None:
        """Aid «said_engine»: when this web_search of the web is held because the person's words of this turn name a
        search engine as where to search, its result (with that engine's results page for the query); None, it runs.
        Said once in a turn, and only when browser_navigate is in the catalog to open it."""
        open_wire = self.wires.name("browser.navigate")
        if name != "web.search" or turn.get("beat") or turn.get("engine_told") or not _aid_on("said_engine")                 or open_wire not in self.wire_to_op or call["arguments"].get("source") not in (None, "web"):
            return None
        words = str(turn.get("said") or turn.get("text") or "")
        query = str(call["arguments"].get("query") or "").strip()
        engine = _engine_said(words, query)
        return engine_said_not_run(call["wire"], engine, query, open_wire) if engine and query else None

    def _recalled_sent(self, turn: dict[str, Any], name: str, call: dict[str, Any]) -> list[str]:
        """PRIV2 (privacy): the words of this call, as written, that it would send out of the PC (its effect in the
        catalog is the network) and are names memory gave in this session; [] when none. PRIV4 (RVS41 A1, A2): every
        such call, in every message: what lets it out is the person's typed «Sí» to the App, which holds it
        (NativeTurnLoop.HeldForTheYes); nothing the mind counts or reads of their words. Only the form, never what was
        asked: a name «busca a <contacto>» asks for is held too. In a heartbeat, also the names it read of memory."""
        if SENT_EFFECT not in (self.effects.get(call["wire"]) or []):
            return []
        names = self._recalled_names | _text_names(str(turn.get("read") or ""))
        # PRIV5 (RVS43 A3): as it goes out, a long address the model wrote as its short reference put back.
        sent = _values_text(self._expand(call["arguments"]))
        return list(dict.fromkeys(part for part in _PARTS.findall(sent) if _fold(part) in names))

    def _left_out(self, turn: dict[str, Any], name: str, call: dict[str, Any]) -> list[str]:
        """Aid «query_left_name»: the names the person said that this web_search leaves out; said once in a turn. PRIV2
        (privacy): never one memory gave in this session, which its next would send to the web."""
        if name != "web.search" or turn.get("beat") or turn.get("left_told") or not _aid_on("query_left_name"):
            return []
        return [left for left in _names_left_out(str(turn.get("text") or ""), call["arguments"])
                if not self._recalled_any(_parts(left), names=True)]

    def _left_out_back(self, request_id: Any, turn: dict[str, Any], call: dict[str, Any], reply: dict | None,
                       stage: str, started: float, names: list[str]) -> dict[str, Any]:
        """A search held by «query_left_name» goes back to the model with the names and the call; nothing queued behind
        it runs: it decides again, with its tools."""
        turn["left_told"] = True
        done = turn.setdefault("done", [])
        done.append(f"{call['wire']} → {LEFT_NAME_REFUSED}")
        line = _said_once(done) if _aid_on("facts_once") else done
        result = left_name_not_run(call["wire"], names)
        for later in [call, *(turn.get("queue") or [])]:
            told = result + TURN_FACTS + "; ".join(line) + "]" if later is call else _not_run_after(later)
            turn["conv"].append({"role": "tool", "tool_call_id": later["id"], "content": told})
            turn.setdefault("receipts", []).append({
                "op": self.wire_to_op.get(later["wire"], later["wire"]), "tool": later["wire"],
                "arguments": later["arguments"], "observation": result if later is call else _not_run_after(later),
                "outcome": GIST_NOT_RUN, "completed": False,
                "read": self.risk.get(later["wire"]) == "read_only"})
        turn["queue"], turn["awaiting"] = [], None
        private = bool(turn.get("private"))
        self._log(stage, started, reply, text=None if private else turn["text"], kind="query_left_name",
                  operation=self.wire_to_op.get(call["wire"], call["wire"]),
                  arguments=None if private else call["arguments"], content=None)
        return self._next(request_id, "turn.continue", turn)

    def _held_back(self, request_id: Any, turn: dict[str, Any], call: dict[str, Any], reply: dict | None,
                   stage: str, started: float, result: str, refused: str, kind: str) -> dict[str, Any]:
        """A call held by «unopened_app» or «said_file_name» goes back to the model with why, and the calls queued
        behind it (chosen on the same reading) do not run: the model decides again, with its tools."""
        done = turn.setdefault("done", [])
        done.append(f"{call['wire']} → {refused}")
        line = _said_once(done) if _aid_on("facts_once") else done
        for later in [call, *(turn.get("queue") or [])]:
            told = result + TURN_FACTS + "; ".join(line) + "]" if later is call else _not_run_after(later)
            turn["conv"].append({"role": "tool", "tool_call_id": later["id"], "content": told})
            turn.setdefault("receipts", []).append({
                "op": self.wire_to_op.get(later["wire"], later["wire"]), "tool": later["wire"],
                "arguments": later["arguments"], "observation": result if later is call else _not_run_after(later),
                "outcome": GIST_NOT_RUN, "completed": False,
                "read": self.risk.get(later["wire"]) == "read_only"})
        turn["queue"], turn["awaiting"] = [], None
        private = bool(turn.get("private"))
        self._log(stage, started, reply, text=None if private else turn["text"], kind=kind,
                  operation=self.wire_to_op.get(call["wire"], call["wire"]),
                  arguments=None if private else call["arguments"], content=None)
        return self._next(request_id, "turn.continue", turn)

    # ---- trace ---------------------------------------------------------------------------------------------
    def forget_trace(self) -> bool:
        """Auditoría de la mente (w8, 2026-10-23): the person had BAXY forget everything («olvida todo») or deleted every
        conversation, and the App deletes its own conversation log then; this trace kept their words, BAXY's answers and
        the calls' arguments in clear text, and so did its archive (turns.jsonl.1, __main__.bounded_trace). Both go, the
        way the voice's rows are written (one at a time); what comes after is traced again. Whether none is left (a file
        another reader holds open is emptied instead; if not even that, it stays and the next forget takes it)."""
        # PRIV4 (RVS41 A4): what the guards kept of memory goes too. PRIV5 (RVS43 B1): but for what the open conversation
        # still shows the model (the App keeps it on screen), whose names it may still send out; as in a session taken
        # up (RVS44 B1): of a body left out or a cut turn, what BAXY said of it is what the model still reads.
        self._recalled, self._recalled_names = set(), set()
        self._keep_recalled(self.conversation, taken_up=True)
        left = False
        with self._log_lock:
            for path in (self.trace, self.trace.with_name(self.trace.name + ".1")):
                try:
                    path.unlink(missing_ok=True)
                except OSError:
                    try:
                        path.open("w", encoding="utf-8").close()
                    except OSError:
                        left = True
        return not left

    def _log(self, stage: str, started: float, reply: dict[str, Any] | None, **fields: Any) -> None:
        timings = (reply or {}).get("timings") or {}
        # Every time of the trace is read on perf_counter (al máximo V4): on Windows, Python 3.12's monotonic clock
        # moves in steps of ~15.6 ms, and every ms was a multiple of it. The voice's times (voice.speak) too.
        # PEQ1 (grupo 25): the time says its zone; with none, a reading of a real session took it for UTC.
        row = {"t": _dt.datetime.now().astimezone().isoformat(timespec="milliseconds"), "stage": stage,
               "ms": round((time.perf_counter() - started) * 1000),
               "cache_n": timings.get("cache_n"), "prompt_n": timings.get("prompt_n"), "prompt_ms": timings.get("prompt_ms"),
               "predicted_n": timings.get("predicted_n"), "predicted_ms": timings.get("predicted_ms"), **fields}
        if stage == "turn.decide" and self._ear_unsure:
            row["ear_unsure"], self._ear_unsure = self._ear_unsure, []
        if stage == "turn.decide" and self.arrived is not None:
            row["before_ms"], self.arrived = round((started - self.arrived) * 1000), None
            row["app_ms"], self.app_ms = self.app_ms, None
        if timings:
            # Noche P0.5: prompt_n is only what was read again. With the whole prompt (usage) and the prefix (tools,
            # system and the warm-up's few words), each prompt splits into prefix, history and what is new (within those
            # few tokens), and a cut shows as the cache it lost.
            row.update(prompt_tokens=((reply or {}).get("usage") or {}).get("prompt_tokens"),
                       prefix_n=self.prefix_tokens)
        doubt = self._doubt_of(reply, fields.get("call_index") or 0)  # P2.40: the doubt of the call held, if queued
        if doubt is not None:
            doubt.pop("written", None)  # the call's own text up to its weakest token: only for reading the rivals
            row["doubt"] = doubt
        if self._judged is not None and stage.startswith("turn."):
            # Only a turn's own row carries the decision model's answer: the voice thread logs here too (voice.speak).
            row["system_one"], self._judged = self._judged, None
        self._write_row(row)

    # PRV1 (revisión de privacidad 2026-11-09, PRIV-02): the trace kept, in clear text and for up to 100 MB, every word
    # the person said, BAXY's answers and each call's arguments, and no text of the product said so. The trace is for
    # measuring (times, what was called, what failed); the identity says what BAXY keeps of the person: «las
    # preferencias del usuario, lo que suele pedir, y la conversación reciente», which «se puede ver, editar y borrar
    # entero» (documentacion/00_IDENTIDAD.md, «Memoria y privacidad»), and that is the kept conversations, sealed. So
    # the product's trace keeps no words (trace_words False, set by __main__.trace_words): only these fields of a row,
    # which hold times, counts, names of operations and of rules, and codes. A field not listed here is not written:
    # a new one that carries words stays out without anyone remembering to hide it. A bench's run, or a PC whose
    # owner asks for it (BAXY_TRACE_WORDS=1), keeps the whole row, as every row was until now.
    TRACE_FACTS = frozenset((
        "t", "stage", "ms", "cache_n", "prompt_n", "prompt_ms", "predicted_n", "predicted_ms", "prompt_tokens",
        "prefix_n", "before_ms", "app_ms", "ear_unsure", "doubt", "doubt_of", "kind", "operation", "operations", "code",
        "error", "failure", "call_index", "cleared", "clock", "cut", "echo", "intervene", "kept", "messages", "named",
        "notice", "restored", "round", "saved", "sound_at", "sound_ms", "timed_out", "words", "yielded", "action",
        "lang", "minutes", "exit_code", "restart", "aids", "findings", "early"))
    trace_words = True
    # Revisión a ciegas de PRV1: the name of a row's operation is the one the model wrote for its call, and a name that
    # is no tool of BAXY's (a call written as text, another model through the translator) is the model's own words. A
    # row without words says this of it instead.
    UNLISTED = "(unlisted)"

    def _own_names(self) -> frozenset[str]:
        """Every name of a tool or of an operation that is BAXY's: what the last catalog gave, by both its names."""
        tools = self.tools or (ASK_USER, CONFIRM, CALCULATE)
        return frozenset((CONFIRM_OPERATION, *(tool["function"]["name"] for tool in tools),
                          *self.wire_to_op, *self.wire_to_op.values(), *self.withheld, *self.withheld.values()))

    @classmethod
    def _without_words(cls, row: dict[str, Any], own: Collection[str] | None = None) -> dict[str, Any]:
        kept = {key: value for key, value in row.items() if key in cls.TRACE_FACTS}
        if own is not None:
            for key in ("operation", "doubt_of"):
                if isinstance(kept.get(key), str) and kept[key] not in own:
                    kept[key] = cls.UNLISTED
            if isinstance(kept.get("operations"), (list, tuple)):
                kept["operations"] = [name if name in own else cls.UNLISTED for name in map(str, kept["operations"])]
        if isinstance(kept.get("aids"), (dict, list, tuple, set)):  # which aids, never what they said (as a private turn's row)
            kept["aids"] = sorted(str(aid) for aid in kept["aids"])
        else:
            kept.pop("aids", None)
        if isinstance(kept.get("findings"), list):  # which rules, never what was said nor the fact it was weighed against
            kept["findings"] = [{"rule": finding.get("rule")} for finding in kept["findings"] if isinstance(finding, dict)]
        else:
            kept.pop("findings", None)
        return kept

    def _write_row(self, row: dict[str, Any]) -> None:
        if not self.trace_words:
            row = self._without_words(row, self._own_names())
        holding = self._holding
        if holding is not None and holding[0] == threading.get_ident():
            holding[1].append(row)  # a decision made early: written only if it is used (early.py)
            return
        try:
            line = whole_code_points(json.dumps(row, ensure_ascii=False, default=str))  # a lone surrogate: U+FFFD
            with self._log_lock, self.trace.open("a", encoding="utf-8") as out:
                out.write(line + "\n")
        except OSError:
            pass


def _relanguage() -> None:
    """ING5: what this module builds out of its texts, built again once they are in the language in use
    (harness_language.use): the system text and the parts the heartbeat leaves out, what a doubt's note starts
    with, the pattern of a read still shown and the applications' places. In Spanish, the values written above."""
    rebind = harness_language.rebind
    system = behavior.head(behavior.factory()) + RULES
    can_do = system[system.index("\n11. "):]
    rebind("mind", "SYSTEM", system)
    rebind("mind", "_CAN_DO", can_do)
    rebind("mind", "BEAT_SYSTEM", system.replace(_ASKED_IF_DONE, "").replace(can_do, "").replace(_REPEAT, ""))
    rebind("mind", "DOUBT_ASKED", DOUBT_NOTE[:DOUBT_NOTE.index("{call}")])
    rebind("mind", "DOUBT_OTHER_ASKED", DOUBT_OTHER_NOTE[DOUBT_OTHER_NOTE.index("{call}") + len("{call}"):
                                                         DOUBT_OTHER_NOTE.index("{other}")])
    rebind("mind", "_READ_KEPT", re.compile(re.escape(OUTPUT_READ) + "(?!" + re.escape(READ_OMITTED) + ")"))
    rebind("mind", "APP_PLACES", _app_places())
