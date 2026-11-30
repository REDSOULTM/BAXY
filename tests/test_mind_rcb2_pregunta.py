"""RCB2 (S7c-1 de las secuencias del revisor, medido por I157: 10 de 10). REC1 añadió a la pregunta tipada del lector
de rutinas que «t» se escriba en las formas de palabra que dijo la persona. Con una rutina que la guía ya tiene «de
palabra», esperando el «¿La guardo?», a una pregunta ajena («¿la pausaste?») el 4B escribía entonces la pregunta entera
como palabra y orden nuevas, y la guía la proponía («Cuando digas «la pausaste»: «la pausaste». ¿La guardo?»); la 1.5.6
volvía a preguntar. El texto de REC1 es el que BAXY dice a una hora: con la rutina ya «de palabra» la pregunta va sin
esa frase (la de la 1.5.6); en todo lo demás, igual que la de REC1, byte a byte (cambiar su redacción cambió lo que el
4B escribía de un texto a una hora). Lo que decide el modelo se mide con el 4B (INFORME_RCB2); aquí se fija la
pregunta."""
from __future__ import annotations

from baxy_mind import routine_fill
from baxy_mind import routine_guide as forms

# The reader's question as REC1 (int-157) wrote it, and as the 1.5.6 had it.
REC1_LINE = ("words asking for it; with k word, the order BAXY will do. Write t in the word forms they said, never changed "
             "into BAXY's voice or into another form of a word (a verb stays as they said it).\n")
BASE_LINE = "words asking for it; with k word, the order BAXY will do.\n"


def _note(kind: str | None) -> str:
    guide = forms.Guide(lang="es")
    guide.kind = kind
    if kind == "word":
        guide.phrase, guide.order, guide.step = "abre el bloc de notas", "abre el bloc de notas", "confirm"
    body = routine_fill.body([("user", "abre el bloc de notas")], "¿la pausaste?", guide, "¿La guardo?", 0)
    return body["messages"][0]["content"]


def test_a_routine_of_a_word_is_asked_without_the_word_forms_of_a_text_at_an_hour() -> None:
    note = _note("word")
    assert "word forms" not in note
    assert BASE_LINE in note
    assert "¿la pausaste?" in note and '"p": "abre el bloc de notas"' in note


def test_a_routine_at_an_hour_or_not_yet_known_is_asked_as_rec1_asked_it() -> None:
    for kind in ("time", None):
        note = _note(kind)
        assert REC1_LINE in note
        assert note.count("word forms") == 1
