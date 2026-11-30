"""Rule ``place_unseen`` of the answer check and its aid ``check_place_seen`` (EPIC1; T24b of VIVO7: «¿tengo el juego Zorbelia
Quest en Epic? búscalo en la tienda de Epic» → the library check, app_open asking the launcher for the results of the title, a
reading of the launcher's window that said «actualización requerida», and the answer «La tienda de Epic no muestra ese juego»).
The fact is only how far the turn went: the call asked, the reading does not hold the value. Only the form is compared."""
import json
from pathlib import Path

import pytest

from baxy_mind.answer_check import check
from test_answer_check import _r
from test_mind_final import _call, _mind, _say

TITLE = "Zorbelia Quest"
SAID = "No tienes Zorbelia Quest en tu biblioteca de Epic. La tienda de Epic no muestra ese juego."
REQUEST = "¿tengo el juego Zorbelia Quest en Epic? búscalo en la tienda de Epic"


def _library() -> dict:
    return _r("game.entitlement.named", {"status": "completed", "verification": "output_only", "observed": {
        "store": "epic", "state": "not_in_local_library_cache", "title": TITLE}}, {"store": "epic", "title": TITLE})


def _open(read_back: bool | None = False, place: str | None = "results", value: str | None = TITLE) -> dict:
    observed = {"appId": "Epic Games Launcher", "displayName": "Epic Games Launcher", "placeRequested": True,
                "effectReadBack": read_back, "processName": "EpicGamesLauncher"}
    if read_back is None:
        del observed["effectReadBack"]
    arguments = {"appId": "Epic Games Launcher"}
    if place:
        arguments["place"] = place
    if value:
        arguments["placeValue"] = value
    return _r("app.open", {"status": "completed", "verification": "delivered_only", "observed": observed}, arguments)


def _look(text: str) -> dict:
    return _r("input.visible.controls", {"status": "completed", "verification": "output_only", "view": text},
              {"application": "Epic Games Launcher", "includeText": True})


UPDATE = ("Ventana «Iniciador de Epic Games» (EpicGamesLauncher, window 201398), al frente\nControles:\n"
          "[0] Button «Cerrar» (arriba der.)\nTexto: Actualización requerida\nEs necesario actualizar el Iniciador de Epic Games")
RESULTS = ("Ventana «Epic Games Store» (EpicGamesLauncher, window 201398), al frente\nControles:\n"
           "[0] Edit «Buscar» (arriba) = Zorbelia Quest\nTexto: Resultados de la búsqueda\nNo hay resultados para «Zorbelia Quest»")


def _flagged(receipts: list[dict], answer: str = SAID) -> list[dict]:
    return [f for f in check(answer, REQUEST, receipts, []) if f["rule"] == "place_unseen"]


def test_the_t24b_chain_is_flagged_with_the_fact_of_how_far_it_went() -> None:
    found = _flagged([_library(), _open(), _look(UPDATE)])
    assert len(found) == 1
    assert TITLE in found[0]["fact"] and "results" in found[0]["fact"] and "no contiene" in found[0]["fact"]
    assert "app_open" in found[0]["fact"]


@pytest.mark.parametrize("receipts", [
    [_library(), _open(), _look(RESULTS)],  # the reading holds the title: it shows what the search found
    [_library(), _open(), _look(UPDATE), _look(RESULTS)],  # any reading that holds it
    [_library(), _open()],  # nothing was read afterwards: not this rule's case (the place rule and the call's own next)
    [_library(), _look(UPDATE), _open()],  # the reading came before the call
    [_library(), _open(read_back=True), _look(UPDATE)],  # the place was read back
    [_library(), _open(place=None, value=None), _look(UPDATE)],  # no place asked
    [_library(), _open(value=None), _look(UPDATE)],  # a place with no value: nothing to look for
    [_library(), _open(), _r("input.visible.controls", {"status": "failed", "error": "window_not_found"})],  # no reading
])
def test_nothing_is_said_when_the_reading_holds_the_value_or_there_is_none_to_compare(receipts: list[dict]) -> None:
    assert not _flagged(receipts)


def test_the_value_is_compared_with_its_case_and_accents_aside() -> None:
    assert not _flagged([_open(value="Cronicas de Vartel"), _look("Texto: CRÓNICAS DE VARTEL (Edición Estándar)")])
    assert _flagged([_open(value="Crónicas de Vartel"), _look("Texto: Crónicas de otro reino")])


PAGE = ("Ventana «Epic Games Store» (EpicGamesLauncher, window 201398), al frente\nControles:\n"
        "[0] Button «Regalar» (derecha)\nTexto: Zorbelia Quest\nEdición estándar")


def test_a_value_written_as_an_address_is_compared_by_its_letters_with_the_reading_that_holds_the_title() -> None:
    # APPB15 (VIVOPC8 envíos 2 y 3): the model asked app_open for the game's page with the title written as the store's
    # address («zorbelia-quest»); the window read after it was that page, with the title in words. Hyphens are no
    # letters: the reading holds the value, so the rule has nothing to say (it told «nothing was read» over an open page).
    assert not _flagged([_open(place="game", value="zorbelia-quest"), _look(PAGE)])
    assert not _flagged([_open(place="game", value="Zorbelia_Quest"), _look(PAGE)])
    assert not _flagged([_open(place="game", value="zorbelia-quest"), _look("Texto: Zorbelia\nQuest")])


def test_a_value_written_as_an_address_is_still_flagged_when_the_reading_lacks_its_letters() -> None:
    assert _flagged([_open(place="game", value="zorbelia-quest"), _look(UPDATE)])
    assert _flagged([_open(place="game", value="zorbelia-quest"), _look("Texto: Zorbelia Quartz")])


def test_only_hyphens_underscores_and_spaces_are_set_aside_so_a_value_of_symbols_is_not_cut_to_nothing() -> None:
    # Review of APPB15: a value with no letters («-») must not become an empty text that every reading holds, and «C++» must
    # not become «c».
    assert _flagged([_open(place="game", value="-"), _look(PAGE)])
    assert _flagged([_open(place="game", value="C++"), _look("Texto: C y más cosas")])
    assert not _flagged([_open(place="game", value="C++"), _look("Texto: Curso de C++ para todos")])


def test_an_address_made_of_a_title_with_signs_is_compared_by_its_letters() -> None:
    # Second review of APPB15: the place makes a title into its address keeping only letters and digits
    # (ApplicationPlaces.Slug), so «Baldur's Gate 3» is «baldurs-gate-3» and «Mario & Luigi» is «mario-luigi».
    assert not _flagged([_open(place="game", value="baldurs-gate-3"), _look("Texto: Baldur's Gate 3\n49,99 €")])
    assert not _flagged([_open(place="game", value="dark-souls-remastered"), _look("Texto: Dark Souls: Remastered")])
    assert not _flagged([_open(place="game", value="mario-luigi"), _look("Texto: Mario & Luigi")])
    assert _flagged([_open(place="game", value="mario-luigi"), _look("Texto: Mario y Luisa")])


def test_a_title_in_words_keeps_its_spaces_so_a_short_value_does_not_match_across_words() -> None:
    assert _flagged([_open(place="game", value="A B"), _look("Texto: una mesa: Table")])
    assert not _flagged([_open(place="game", value="A B"), _look("Texto: el juego A\nB y más")])
    # Third review: a run of spaces in the value is one space (it was compared as written and flagged a reading that holds it).
    assert not _flagged([_open(place="game", value="A  B"), _look("Texto: el juego A B y más")])


def test_an_address_is_compared_by_its_runs_of_letters_and_digits_as_the_place_makes_it() -> None:
    # Third review of APPB15: the place keeps only a-z and 0-9 of a title, a hyphen for each run of anything else
    # («Straße der Könige» → «stra-e-der-konige»), so the address is told from the reading by those runs, whole ones:
    # a short address does not match inside a word or the window's header, and a sign left inside it is no reason to
    # compare it as written.
    assert not _flagged([_open(place="game", value="stra-e-der-konige"), _look("Texto: Straße der Könige")])
    assert not _flagged([_open(place="game", value="baldur's-gate-3"), _look("Texto: Baldur's Gate 3")])
    assert not _flagged([_open(place="game", value="dark-souls:-remastered"), _look("Texto: Dark Souls: Remastered")])
    assert not _flagged([_open(place="game", value="zorbelia--quest-"), _look("Texto: Zorbelia Quest")])
    assert _flagged([_open(place="game", value="a-b"), _look("Texto: una mesa: Table")])
    assert _flagged([_open(place="game", value="13-98"), _look("Ventana «Tienda» (EpicGamesLauncher, window 201398), al frente")])
    assert _flagged([_open(place="game", value="art-of-war"), _look("Texto: Heart of War")])
    # Fourth review: the end of the address is a run's end too; an address that is not all a-z/0-9 is no address the place
    # makes (compared as written, as before); and it must join at least two runs of the reading (one word is no title).
    assert _flagged([_open(place="game", value="zorbelia-quest"), _look("Texto: Zorbelia Questline")])
    assert _flagged([_open(place="game", value="ペルソナ-5"), _look(UPDATE + "\n[5] Button «Más»")])
    assert _flagged([_open(place="game", value="a-b"), _look("Texto: AB")])
    assert _flagged([_open(place="game", value="the-rapist"), _look("Texto: Therapist")])
    assert _flagged([_open(place="game", value="go-d"), _look("Texto: God of War")])


SEQUEL_PAGE = ("Ventana «Epic Games Store» (EpicGamesLauncher, window 201398), al frente\nControles:\n"
               "[0] Button «Cerrar» (arriba der.)\n[1] Text «Zorbelia Quest»\n[2] Button «Comprar»")


def test_the_index_of_the_next_control_does_not_complete_a_title() -> None:
    # RVAPPB15 C1: the runs of the reading crossed into the index of the next control, so a sequel's address
    # («zorbelia-quest-2») was held by the page of the first game when the line after its title began with «[2]». The index
    # is how the reading numbers its controls, not a word the window shows.
    assert _flagged([_open(place="game", value="zorbelia-quest-2"), _look(SEQUEL_PAGE)])
    assert not _flagged([_open(place="game", value="zorbelia-quest"), _look(SEQUEL_PAGE)])
    # A number the window does show after the title still counts (a price, a sequel's own title).
    assert not _flagged([_open(place="game", value="zorbelia-quest-2"), _look("[1] Text «Zorbelia Quest 2»\n[2] Button «Comprar»")])


def test_the_head_of_a_control_line_is_a_border_and_not_a_word_of_the_window() -> None:
    # Review of APPB15C: taking the index out let the kind of the next control join the title before it
    # («zorbelia-quest-button» held by «Zorbelia Quest» over «[2] Button …»), and it took out a «[2]» the window does show.
    # The head of a control's line («[2] Button», «[3] » with no kind) is where one control ends: no runs join across it.
    assert _flagged([_open(place="game", value="zorbelia-quest-button"), _look(SEQUEL_PAGE)])
    assert _flagged([_open(place="game", value="zorbelia-quest-text"), _look(SEQUEL_PAGE.replace("Button «Comprar»", "Text «Comprar»"))])
    assert _flagged([_open(place="game", value="zorbelia-quest"), _look("[1]  «Zorbelia»\n[2]  «Quest»")])
    assert not _flagged([_open(place="game", value="game-2"), _look("Texto: Game [2]")])
    assert not _flagged([_open(place="game", value="game-2"), _look("[1] Text «Game [2]»\n[2] Button «Comprar»")])
    # Second look of that review: the reading also lists controls on one line, after «| » or «, » («Seleccionados o
    # activados: [1] Text «…» | [2] Button «…»»); the head of each is a border there too.
    assert _flagged([_open(place="game", value="zorbelia-quest-2"),
                     _look("Seleccionados o activados: [1] Text «Zorbelia Quest» | [2] Button «Comprar»")])
    assert _flagged([_open(place="game", value="zorbelia-quest-2"), _look("cerca: [1] Text «Zorbelia Quest», [2] Button «Comprar»")])
    assert not _flagged([_open(place="game", value="zorbelia-quest"),
                         _look("Seleccionados o activados: [1] Text «Zorbelia Quest» | [2] Button «Comprar»")])


LONGER_PAGE = ("Ventana «Epic Games Store» (EpicGamesLauncher, window 201398), al frente\nControles:\n"
               "[0] Button «Cerrar» (arriba der.)\n[1] Text «A B C» (centro)\nTexto: A B C\nEdición estándar")
NOT_FOUND = ("Ventana «Epic Games Store» (EpicGamesLauncher, window 201398), al frente\nControles:\n"
             "[0] Button «Cerrar» (arriba der.)\n[1] Edit «Buscar» (arriba) = Zorbelia Quest\n[2] Button «Filtros» (izq.)\n"
             "Texto: Página no encontrada\nLo sentimos, no encontramos la página que buscas.")
LIST = ("Ventana «Epic Games Store» (EpicGamesLauncher, window 201398), al frente\nControles:\n"
        "[0] Button «Cerrar» (arriba der.)\n[1] Edit «Buscar» (arriba) = Zorbelia Quest\n[2] Text «Zorbelia Quest» (centro)\n"
        "Texto: Resultados de la búsqueda\nZorbelia Quest\nEdición estándar")


def test_limit_an_address_is_held_by_a_longer_title_that_begins_with_it() -> None:
    # RVAPPB15 C2, a limit and not a wish: the reading holds a value when it holds its runs one after another, wherever they
    # are; a longer title that begins with them («A B C» for «a-b») holds it. The value in words did the same before APPB15
    # («A B» is in «A B C»). The rule only tells whether the reading holds what was asked for, not that it is that page.
    assert not _flagged([_open(place="game", value="a-b"), _look(LONGER_PAGE)])
    assert not _flagged([_open(place="game", value="A B"), _look(LONGER_PAGE)])
    assert _flagged([_open(place="game", value="a-b-c-d"), _look(LONGER_PAGE)])


def test_limit_an_address_is_held_by_what_was_typed_in_the_search_box_on_a_page_without_it() -> None:
    # RVAPPB15 C2: the whole reading counts, the search box's text too («Edit «Buscar» = …»), so a page that does not show
    # the game (a page not found, a list of results) holds the value when the title is still typed there. Measured on the
    # path of VIVOPC9 (an address cut short gives a page not found with the title in the search box): APPB15C, C3.
    for page in (NOT_FOUND, LIST):
        assert not _flagged([_open(place="game", value="zorbelia-quest"), _look(page)])
        assert not _flagged([_open(place="game", value="Zorbelia Quest"), _look(page)])
    assert _flagged([_open(place="game", value="zorbelia-quest"), _look(NOT_FOUND.replace(" = Zorbelia Quest", ""))])


SLUGS = Path(__file__).parent / "fixtures" / "place_slugs.v1.json"


def test_every_address_of_the_table_shared_with_slug_is_held_by_its_title_in_words() -> None:
    # RVAPPB15 m1: _holds_value copies in Python the runs ApplicationPlaces.Slug keeps; the C# test
    # (ApplicationPlacesTests.EveryTitleOfTheSharedTableBecomesItsAddress) holds Slug to this same table.
    rows = json.loads(SLUGS.read_text(encoding="utf-8"))["titles"]
    assert rows
    for row in rows:
        page = "Ventana «Epic Games Store» (EpicGamesLauncher, window 201398), al frente\nControles:\n" \
               f"[1] Text «{row['title']}» (centro)\n[2] Button «Comprar»\nTexto: {row['title']}"
        assert not _flagged([_open(place="game", value=row["slug"]), _look(page)]), row
        assert _flagged([_open(place="game", value=row["slug"] + "-9"), _look(page)]), row


def test_it_is_said_whatever_the_answer_says_and_the_fact_is_the_same() -> None:
    honest = "No tienes Zorbelia Quest en tu biblioteca de Epic. El lanzador pide una actualización antes de seguir."
    receipts = [_library(), _open(), _look(UPDATE)]
    assert _flagged(receipts, honest)[0]["fact"] == _flagged(receipts)[0]["fact"]


def _chain(mind) -> dict:
    mind.decide(1, REQUEST)
    mind.continue_turn(2, _library()["observation"])
    mind.continue_turn(3, _open()["observation"])
    return mind.continue_turn(4, _look(UPDATE)["observation"])


def _epic_mind(tmp_path: Path, replies: list):
    mind, server = _mind(tmp_path, replies)
    mind.wire_to_op = {"game_entitlement_named": "game.entitlement.named", "app_open": "app.open",
                       "input_visible_controls": "input.visible.controls"}
    mind.risk = {**mind.risk, "game_entitlement_named": "read_only", "app_open": "low", "input_visible_controls": "read_only"}
    return mind, server


CALLS = [_call("game_entitlement_named", {"store": "epic", "title": TITLE}),
         _call("app_open", {"appId": "Epic Games Launcher", "place": "results", "placeValue": TITLE}),
         _call("input_visible_controls", {"application": "Epic Games Launcher", "includeText": True})]


def test_the_model_is_told_the_fact_once_and_its_second_answer_is_spoken(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    second = "No tienes Zorbelia Quest en tu biblioteca de Epic; la tienda no se llegó a ver, el lanzador pide actualizarse."
    mind, server = _epic_mind(tmp_path, [*CALLS, _say(SAID), _say(second)])
    result = _chain(mind)
    assert result["reply"] == second
    note = server.bodies[-1]["messages"][-1]["content"]
    assert "Nota interna" in note and TITLE in note and "no contiene" in note
    assert len(server.bodies) == 5, "one answer, one note, one answer: never asked a third time"


def test_the_rule_is_an_aid_that_can_be_switched_off(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.setenv("BAXY_AYUDAS", "answer_check")
    mind, _ = _epic_mind(tmp_path, [*CALLS, _say(SAID)])
    assert _chain(mind)["reply"] == SAID



# RVAL5 AV1 (I178): the rule is general (any app_open with a place and a value), and app_places declares a value for
# Spotify's results too: the note the model reads must not speak of a store or a game there, where there are neither.
SONG = "Lluvia de Prueba"
SPOTIFY = ("Ventana «Spotify Premium» (Spotify, window 301122), al frente\nControles:\n[0] Button «Inicio» (arriba izq.)\n"
           "Texto: Inicio\nBuenas noches")


@pytest.mark.parametrize("language", ["es", "en"])
def test_a_place_that_is_not_a_store_is_not_told_as_a_store_or_a_game(tmp_path: Path, monkeypatch, language: str) -> None:
    from baxy_mind import harness_language
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    harness_language.use(language)
    try:
        mind, server = _mind(tmp_path, [
            _call("app_open", {"appId": "Spotify", "place": "results", "placeValue": SONG}),
            _call("input_visible_controls", {"application": "Spotify", "includeText": True}),
            _say(f"Spotify no tiene «{SONG}»."), _say("Abrí la búsqueda en Spotify; lo que muestra no se llegó a ver.")])
        mind.wire_to_op = {"app_open": "app.open", "input_visible_controls": "input.visible.controls"}
        mind.risk = {**mind.risk, "app_open": "low", "input_visible_controls": "read_only"}
        mind.decide(1, f"busca {SONG} en Spotify y dime si está")
        opened = _r("app.open", {"status": "completed", "verification": "delivered_only", "observed": {
            "appId": "Spotify", "displayName": "Spotify", "placeRequested": True, "effectReadBack": False,
            "processName": "Spotify"}}, {"appId": "Spotify", "place": "results", "placeValue": SONG})
        mind.continue_turn(2, opened["observation"])
        mind.continue_turn(3, _r("input.visible.controls", {"status": "completed", "verification": "output_only",
                                                             "view": SPOTIFY}, {"application": "Spotify"})["observation"])
        note = server.bodies[-1]["messages"][-1]["content"]
    finally:
        harness_language.use("es")
    assert SONG in note, note
    words = {"es": ("tienda", "juego"), "en": ("store", "game")}[language]
    assert not any(w in note.lower() for w in words), note
