"""GUA10C (RVT18 B2): GUA10's own word pattern for button labels took the module's ``_WORDS``, so four helpers that have
nothing to do with the dialog (_asked_about, _named_back, _names_left_out, _words_and_names) split numbers and hyphens
otherwise than the base: «qué es el iPhone 15» was asked about «15»."""
import pytest

from baxy_mind import mind


@pytest.mark.parametrize("text, about", [("qué es el iPhone 15", "iphone"), ("qué es la Coca-Cola", "coca-cola"),
                                         ("que es wi-fi", "wi-fi")])
def test_what_is_asked_about_is_read_as_in_the_base(text: str, about: str) -> None:
    assert mind._asked_about(text) == about


def test_the_modules_words_are_the_bases() -> None:
    assert mind._WORDS.pattern == r"[^\W\d_][\w'&-]*"
