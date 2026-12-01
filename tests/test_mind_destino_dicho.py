"""Aid «said_destination», FILEN159 (HELD7 E07, pre-w10: «cámbiale el nombre a borrador_carta.txt» became
filesystem.sandbox.move.named {sourceFileName: borrador_carta.txt, destinationRelativePath: carta.txt} 2 of 3 and 2 of 10,
a name nobody said, with no question). Only the form is compared, as «said_file_name» compares the file a write names and
«said_setting» a setting: the destination's file name (the last part of destinationRelativePath), when it is not the
source's own, must be in the person's words of the conversation or in BAXY's own they heard (a name BAXY offered and they
took): the name whole, its root without the extension, or each of the root's words of three letters or more as a word of
theirs. A word inside another name they said does not count («carta» of «borrador_carta.txt»), and a word of under three
letters is not compared when the name has longer ones (a limit: «version 7» goes on for «version two», as «version 2»
does). A last part with no extension is a folder the file goes into with its own name, not a new name (RVP17A D1).
Nothing is moved; the result says so, as data, and the model decides again: the move written again in that turn goes on
as written. What the person meant is the model's to read, never this aid's."""
import json
from pathlib import Path

from test_mind_final import _call, _mind, _say

MOVE = "filesystem_sandbox_move_named"


def _with_files(tmp_path: Path, replies: list):
    mind, server = _mind(tmp_path, replies)
    mind.tools = [{"type": "function", "function": {
        "name": MOVE, "description": "Mueve (o copia, con copy) un archivo de nombre único.",
        "parameters": {"type": "object", "properties": {
            "copy": {"type": "boolean"}, "destinationRelativePath": {"type": "string"}, "path": {"type": "string"},
            "sourceFileName": {"type": "string"}}, "required": ["destinationRelativePath", "sourceFileName"]}}},
        {"type": "function", "function": {"name": "file_find", "description": "Busca archivos.",
                                          "parameters": {"type": "object", "properties": {
                                              "query": {"type": "string"}}, "required": ["query"]}}}]
    return mind, server


def _not_run(mind) -> list[dict]:
    told = []
    for message in mind.conversation:
        if message["role"] == "tool" and str(message.get("content")).startswith("{"):
            body = json.loads(str(message["content"]).split("\n", 1)[0])
            if body.get("status") == "not_run":
                told.append(body)
    return told


def _move(source: str, destination: str, **more) -> dict:
    return _call(MOVE, {"sourceFileName": source, "destinationRelativePath": destination, **more})


def test_a_new_name_nobody_said_goes_back_with_it_and_their_words(tmp_path: Path, monkeypatch) -> None:
    # E07 as it came: the person named the file to rename and not its new name.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    said = "cámbiale el nombre a borrador_carta.txt"
    mind, server = _with_files(tmp_path, [_move("borrador_carta.txt", "carta.txt"),
                                          _say("¿Qué nombre nuevo le pongo?")])
    step = mind.decide(1, said)
    assert step["kind"] != "action"
    told = _not_run(mind)
    assert len(told) == 1
    assert told[0]["error"] == "name_not_said" and told[0]["name"] == "carta.txt"
    assert told[0]["sourceFileName"] == "borrador_carta.txt" and told[0]["theirWords"] == said
    assert "nothing was moved" in told[0]["reason"] and "«carta.txt»" in told[0]["reason"]
    held = [m["content"] for m in server.bodies[-1]["messages"] if m["role"] == "tool"][-1]
    assert f"{MOVE} → no se ejecutó: le ponía al archivo un nombre que nadie dijo" in held


def test_the_move_again_in_that_turn_goes_on_as_written(tmp_path: Path, monkeypatch) -> None:
    # The person may have said the name in a form this cannot match: told once, the model decides, and it runs.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    again = _move("borrador_carta.txt", "carta.txt")
    mind, _ = _with_files(tmp_path, [again, again])
    step = mind.decide(1, "cámbiale el nombre a borrador_carta.txt")
    assert step["kind"] == "action" and step["arguments"]["destinationRelativePath"] == "carta.txt"
    assert len(_not_run(mind)) == 1


def test_a_new_turn_holds_it_again(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_files(tmp_path, [_move("borrador_carta.txt", "carta.txt"), _say("¿Qué nombre le pongo?"),
                                     _move("borrador_carta.txt", "carta_nueva.txt"), _say("¿Cuál nombre?")])
    mind.decide(1, "cámbiale el nombre a borrador_carta.txt")
    assert mind.decide(2, "no sé, uno mejor")["kind"] != "action"
    assert [t["name"] for t in _not_run(mind)] == ["carta.txt", "carta_nueva.txt"]


def test_a_name_they_said_moves_at_the_first_call(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for said, source, destination in (
            ("ponle carta_final.txt, y déjalo ahí mismo en el escritorio", "borrador_carta.txt", "carta_final.txt"),
            # another case, another extension, the root alone, the words with spaces for the joins
            ("renómbralo a CARTA_FINAL.TXT", "borrador_carta.txt", "Escritorio/carta_final.txt"),
            ("ponle carta_final.md", "borrador_carta.txt", "carta_final.txt"),
            ("ponle de nombre carta final", "borrador_carta.txt", "carta_final.txt"),
            ("llámalo Carta Final", "borrador_carta.txt", "Carta Final.txt"),
            ("rename notes dot t x t on my desktop to shopping list", "notes.txt", "Desktop/shopping list.txt"),
            ("cámbiale el nombre al documento informe final, ponle... informe de enero", "informe final.docx",
             "informe de enero.docx"),
            ("move the budget sheet into the folder taxes twenty twenty five and call it budget old", "budget.xlsx",
             "taxes 2025/budget old.xlsx"),
    ):
        mind, _ = _with_files(tmp_path, [_move(source, destination)])
        step = mind.decide(1, said)
        assert step["kind"] == "action" and step["arguments"]["destinationRelativePath"] == destination, said
        assert _not_run(mind) == [], said


def test_a_move_to_a_folder_keeping_its_name_goes_on(tmp_path: Path, monkeypatch) -> None:
    # The name it keeps is the file's own, whether they said it or a search showed it.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for said, source, destination in (
            ("mueve factura_octubre.pdf a la carpeta Facturas", "factura_octubre.pdf", "Facturas/factura_octubre.pdf"),
            ("mueve la foto playa dos de descargas a imágenes", "playa 2.jpg", "Imágenes\\playa 2.jpg"),
            ("pasa la factura de octubre a Facturas", "Factura_Octubre.PDF", "Facturas/factura_octubre.pdf"),
    ):
        mind, _ = _with_files(tmp_path, [_move(source, destination)])
        step = mind.decide(1, said)
        assert step["kind"] == "action" and step["arguments"]["destinationRelativePath"] == destination, said
        assert _not_run(mind) == [], said


def test_a_name_baxy_offered_and_the_person_took_counts_as_theirs(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_files(tmp_path, [_say("¿Quieres que lo renombre a «carta.txt»?"),
                                     _move("borrador_carta.txt", "carta.txt")])
    mind.decide(1, "cámbiale el nombre a borrador_carta.txt")
    step = mind.decide(2, "sí, dale")
    assert step["kind"] == "action" and step["arguments"]["destinationRelativePath"] == "carta.txt"
    assert _not_run(mind) == []


def test_a_word_inside_another_name_they_said_is_not_the_name(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for said, source, destination in (
            ("cámbiale el nombre a borrador_carta.txt", "borrador_carta.txt", "Desktop/carta.txt"),
            ("ponle otro nombre a informe_ventas_2024.docx", "informe_ventas_2024.docx", "ventas.docx"),
            ("make a copy of tareas.txt, I want to keep the old version", "tareas.txt", "Desktop/tareas_backup.txt"),
    ):
        mind, _ = _with_files(tmp_path, [_move(source, destination), _say("¿Qué nombre?")])
        assert mind.decide(1, said)["kind"] != "action", said
        assert [t["name"] for t in _not_run(mind)] == [destination.replace("\\", "/").split("/")[-1]], said


def test_a_result_and_baxy_words_of_the_turn_do_not_name_it(tmp_path: Path, monkeypatch) -> None:
    # A search lists names the person did not choose, and what BAXY writes with the call after their last words nobody
    # heard.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    spoken = _move("borrador_carta.txt", "carta.txt")
    spoken["choices"][0]["message"]["content"] = "Lo renombro a carta.txt."
    mind, _ = _with_files(tmp_path, [_call("file_find", {"query": "carta"}), spoken, _say("¿Qué nombre le pongo?")])
    assert mind.decide(1, "cámbiale el nombre a borrador_carta.txt")["kind"] == "action"
    step = mind.continue_turn(2, json.dumps({"status": "completed", "observed": {
        "files": ["Desktop/borrador_carta.txt", "Documentos/carta.txt"]}}))
    assert step["kind"] != "action" and [t["name"] for t in _not_run(mind)] == ["carta.txt"]


def test_a_copy_leaves_the_file_as_it_was_and_goes_on(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_files(tmp_path, [_move("tareas.txt", "tareas_backup.txt", copy=True)])
    step = mind.decide(1, "make a copy of tareas.txt, I want to keep the old version")
    assert step["kind"] == "action" and step["arguments"]["copy"] is True and _not_run(mind) == []


def test_with_the_aids_off_it_moves_as_before(tmp_path: Path, monkeypatch) -> None:
    for aids in ("none", "said_app,said_setting"):
        monkeypatch.setenv("BAXY_AYUDAS", aids)
        mind, _ = _with_files(tmp_path, [_move("borrador_carta.txt", "carta.txt")])
        step = mind.decide(1, "cámbiale el nombre a borrador_carta.txt")
        assert step["kind"] == "action" and _not_run(mind) == [], aids


def test_no_destination_name_goes_on_as_written(tmp_path: Path, monkeypatch) -> None:
    # Whether a folder alone or nothing is a destination is the core's to say.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for destination in ("Facturas/", "", None):
        mind, _ = _with_files(tmp_path, [_call(MOVE, {"sourceFileName": "factura.pdf",
                                                      "destinationRelativePath": destination})])
        assert mind.decide(1, "mueve factura.pdf")["kind"] == "action", destination
        assert _not_run(mind) == [], destination


def test_a_folder_alone_keeps_the_file_name_and_goes_on(tmp_path: Path, monkeypatch) -> None:
    # RVP17A D1: with path and a folder that exists, the core takes a folder alone as the destination and the file
    # keeps its name (WindowsSandboxNamedFileAdapter.InFolder), so a last part with no file name form (no extension) is
    # not held: held, the model would read a name, a label and a «next» about a rename nobody asked for. RVW17A N1:
    # this fixes the mind's side only; with no path (the second case) or no such folder the core does otherwise (it
    # renames to that name or refuses), a limit written in LIMITES.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for said, arguments in (
            ("pasa factura_octubre.pdf a la carpeta de facturas de este año",
             {"path": "Documentos", "destinationRelativePath": "Facturas 2026"}),
            ("put the budget sheet in my taxes folder", {"destinationRelativePath": "Documents/Impuestos"}),
    ):
        source = "factura_octubre.pdf" if "factura" in said else "budget.xlsx"
        mind, _ = _with_files(tmp_path, [_call(MOVE, {"sourceFileName": source, **arguments})])
        step = mind.decide(1, said)
        assert step["kind"] == "action" and step["arguments"]["destinationRelativePath"] ==             arguments["destinationRelativePath"], said
        assert _not_run(mind) == [], said


def test_short_words_of_a_new_name_are_not_compared(tmp_path: Path, monkeypatch) -> None:
    # RVP17A P1, a limit fixed as such: words of under three letters of the new name are not compared when it has
    # longer ones, so «version 2» goes on for «version two» because the «2» is left out, not because «two» matches it,
    # and «version 7» goes on just the same.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for destination in ("pitch deck version 2.pptx", "pitch deck version 7.pptx"):
        mind, _ = _with_files(tmp_path, [_move("pitch deck.pptx", destination)])
        step = mind.decide(1, "call it pitch deck version two")
        assert step["kind"] == "action" and _not_run(mind) == [], destination
