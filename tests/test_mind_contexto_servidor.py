"""uso-51 (2026-11-03, «aumentar el contexto»; the owner's budget: 4 GB of VRAM for all of BAXY): how the mind starts
llama-server for the most context inside it (src/baxy_mind/llm_server.py: kv_types, default_context, slots), as
measured on the PC (ft_v1/c5/INFORME_51.md) and, for Vulkan's slots, on an RX 7600 (ft_v1/c5/AMD_TUKIPC_0311.md)."""
import pathlib


def _context(command: list[str]) -> int:
    # ANSW2: with the slot of the questions apart, each slot's cells are --kv-unified-per-slot (-c is the pool).
    flag = "--kv-unified-per-slot" if "--kv-unified-per-slot" in command else "-c"
    return int(command[command.index(flag) + 1])


def test_on_cuda_the_output_matrix_in_ram_leaves_77k_cells_of_q8_0_in_the_4_gb(tmp_path: pathlib.Path, monkeypatch) -> None:
    # Measured on the PC (INFORME_51.md): q8_0 took 4,000 MiB at 53,248 cells. Qwen3.5-4B ties its output to the token
    # embedding (token_embd.weight, Q6_K, 497 MiB); kept on the CPU it frees 496 MiB, and 77,824 cells take 4,032.
    # q4_0 would fit more but lost the gate's close calls, so q8_0 stays. Vulkan and the CPU keep what was measured there.
    from test_mind_gpu import _command

    for name in ("BAXY_RENEW_KV", "BAXY_RENEW_OUTPUT_CPU"):
        monkeypatch.delenv(name, raising=False)
    cuda = _command(monkeypatch, tmp_path, backend="cuda")
    assert (cuda[cuda.index("-ctk") + 1], cuda[cuda.index("-ctv") + 1], _context(cuda)) == ("q8_0", "q8_0", 77824)
    assert cuda[cuda.index("-ot") + 1] == r"token_embd\.weight=CPU"
    cpu = _command(monkeypatch, tmp_path, backend="cpu")
    assert _context(cpu) == 61440 and "-ot" not in cpu  # ATR1: the next preset past Completo's prefix and a turn
    assert _context(_command(monkeypatch, tmp_path, backend="cuda", context=40960)) == 40960


def test_each_cache_and_output_place_keeps_the_context_that_fits_it(tmp_path: pathlib.Path, monkeypatch) -> None:
    # Each written token costs ~9 ms more with the output in RAM: BAXY_RENEW_OUTPUT_CPU=0 goes back to the GPU and to
    # the 53,248 cells that fit there. Another cache asked for (BAXY_RENEW_KV) keeps the cells measured for it.
    from test_mind_gpu import _command

    monkeypatch.delenv("BAXY_RENEW_KV", raising=False)
    monkeypatch.setenv("BAXY_RENEW_OUTPUT_CPU", "0")
    cuda = _command(monkeypatch, tmp_path, backend="cuda")
    assert "-ot" not in cuda and _context(cuda) == 53248
    monkeypatch.setenv("BAXY_RENEW_KV", "q4_0")
    assert _context(_command(monkeypatch, tmp_path, backend="cuda")) == 86016
    monkeypatch.delenv("BAXY_RENEW_OUTPUT_CPU")
    assert _context(_command(monkeypatch, tmp_path, backend="cuda")) == 122880
    monkeypatch.setenv("BAXY_RENEW_KV", "q8_0,q4_0")  # no cells measured for a mixed cache: the CPU's (ATR1)
    assert _context(_command(monkeypatch, tmp_path, backend="cuda")) == 61440


def test_the_conversation_has_one_slot_and_the_questions_apart_another(tmp_path: pathlib.Path, monkeypatch) -> None:
    # VRAM5 (AUD1 F1b): Vulkan had «-np 3 -kvu» for a read of 946 tokens/s against 244 with one slot (AMD_TUKIPC_0311.md).
    # With VUL1's variable one slot read the same on that RX 7600 (AMD3 §3: 1,176 against 1,182 at 2k) for 277 MiB less.
    # ANSW2: on CUDA and the CPU a second slot of one unified cache holds only the questions apart (ask_apart).
    from test_mind_gpu import _command

    for backend in ("vulkan", "cuda", "cpu"):
        command = _command(monkeypatch, tmp_path, backend=backend)
        if backend == "vulkan":
            assert command[command.index("-np") + 1] == "1" and "-kvu" not in command
        else:
            assert command[command.index("-np") + 1] == "2" and "-kvu" in command


def test_only_on_vulkan_the_server_reads_in_batches_of_1024(tmp_path: pathlib.Path, monkeypatch) -> None:
    # Uso-124: a request lasts while the server advances, and it tells that once per batch: 2,048 tokens take over the
    # 24 s a request may go without an advance at the RX 7600's slowest. NVIDIA and the CPU keep their command as it was.
    from test_mind_gpu import _command

    vulkan = _command(monkeypatch, tmp_path, backend="vulkan")
    assert vulkan[vulkan.index("-b") + 1] == "1024"
    for backend in ("cuda", "cpu"):
        assert "-b" not in _command(monkeypatch, tmp_path, backend=backend)


def test_on_vulkan_a_q8_0_cache_of_61k_cells_stays_inside_the_4_gb(tmp_path: pathlib.Path, monkeypatch) -> None:
    # uso-60, measured on the RX 7600 (b11609, INFORME_60.md): the f16 cache took 4,460 MiB of the GPU at 53,248 cells
    # (4,548 by llama.cpp's count), past the 4 GB, and those cells leave the history ~1k tokens beside the 48.8k-token
    # prefix. The f16 cache does not fit 4 GB with the prefix at all; q8_0 does: 61,440 cells take 3,916 MiB, and a q8_0
    # cache past 1 GiB (62,464 cells or more) goes to a path ~4 times slower. The output matrix stays on the GPU: in RAM
    # it halved the decode here (27 → 13.5 tokens/s) and read the prompt 4 times slower. Whatever the GPU's memory.
    from test_mind_gpu import _attention, _command

    for name in ("BAXY_RENEW_KV", "BAXY_RENEW_OUTPUT_CPU", "BAXY_RENEW_CTX"):
        monkeypatch.delenv(name, raising=False)
    vulkan = _command(monkeypatch, tmp_path, backend="vulkan")
    assert _attention(vulkan) == ("q8_0", "q8_0", "on") and _context(vulkan) == 61440
    assert "-ot" not in vulkan
    monkeypatch.setenv("BAXY_RENEW_OUTPUT_CPU", "1")
    assert "-ot" not in _command(monkeypatch, tmp_path, backend="vulkan")
    monkeypatch.setenv("BAXY_RENEW_KV", "f16")  # asked for: faster reads, the 53,248 cells it had (4,460 MiB)
    f16 = _command(monkeypatch, tmp_path, backend="vulkan")
    assert _attention(f16) == ("f16", "f16", "auto") and _context(f16) == 53248


def test_a_cut_on_vulkan_leaves_what_its_slower_cache_reads_in_time(tmp_path: pathlib.Path, monkeypatch) -> None:
    # The q8_0 cache on the RX 7600 reads the history past the prefix at ~174 tokens/s (f16 527, CUDA ~1,440): the
    # 6,144 tokens a cut may leave on CUDA would take ~35 s against the decision's 24. On Vulkan with a quantized K a cut
    # leaves at most 2,048 (~12 s); with f16, CUDA and the CPU, REREAD_TOKENS as before.
    from baxy_mind import llm_server
    from baxy_mind.llm_server import REREAD_TOKENS

    monkeypatch.delenv("BAXY_RENEW_KV", raising=False)
    assert llm_server.LlmServer("m.gguf", "llama-server.exe", backend="vulkan").reread_tokens == 2048
    for backend in ("cuda", "cpu"):
        assert llm_server.LlmServer("m.gguf", "llama-server.exe", backend=backend).reread_tokens == REREAD_TOKENS
    monkeypatch.setenv("BAXY_RENEW_KV", "f16")
    assert llm_server.LlmServer("m.gguf", "llama-server.exe", backend="vulkan").reread_tokens == REREAD_TOKENS


def test_catalog_ready_tells_the_app_the_backend_and_the_prefix_it_read() -> None:
    # Settings → Model → Context (LocalContext in the App): each preset's memory depends on the backend, and its room for
    # the conversation on the prefix the mind really read (fewer tools, a smaller one).
    from types import SimpleNamespace

    from baxy_mind import __main__ as sidecar

    server = SimpleNamespace(ceiling_s=126.0, backend="vulkan", prefix_left=12.5, on_processor=False, context=73728,
                             card_short=None)
    # VRAM4: and the cells the server started with (test_mind_vram_libre).
    assert sidecar.ready_facts(server, 49086) == {"ceiling_s": 126.0, "onProcessor": False, "backend": "vulkan",
                                                  "prefixTokens": 49086, "context": 73728}


def test_the_apps_automatic_context_and_turn_room_are_the_minds() -> None:
    # The App shows «Automático» with the cells default_context gives each backend with the product's cache, and keeps
    # the presets below prefix + TURN_ROOM_TOKENS off (LocalContext.cs holds the same numbers).
    from baxy_mind import llm_server
    from baxy_mind.mind import TURN_ROOM_TOKENS

    app = (pathlib.Path(__file__).resolve().parents[1] / "src" / "Baxy.App" / "LocalContext.cs").read_text(encoding="utf-8")
    assert f"internal const int CudaAutomatic = {llm_server.default_context('cuda', ('q8_0', 'q8_0'), True)};" in app
    assert f"internal const int VulkanAutomatic = {llm_server.default_context('vulkan', ('q8_0', 'q8_0'))};" in app
    assert f"internal const int ProcessorAutomatic = {llm_server.default_context('cpu', ('q8_0', 'q8_0'))};" in app
    assert f"internal const int TurnRoomTokens = {TURN_ROOM_TOKENS};" in app


def test_every_profiles_measured_prefix_and_a_turn_fit_the_context_the_mind_takes_by_itself(tmp_path: pathlib.Path,
                                                                                              monkeypatch) -> None:
    # ATR1 (2026-11-11): with the routines' tools Completo's prefix, as the App measured it (ToolProfile.MeasuredPrefix),
    # is 51,417 tokens, and with a turn 55,001: past the processor's 53,248. The context the mind starts its server with
    # when nothing is chosen, on each backend with the product's cache, holds the largest measured prefix and a turn.
    import re

    from baxy_mind import llm_server
    from baxy_mind.mind import TURN_ROOM_TOKENS
    from test_mind_gpu import _command

    table = (pathlib.Path(__file__).resolve().parents[1] / "src" / "Baxy.App" / "ToolProfile.cs").read_text(encoding="utf-8")
    measured = table[table.index("MeasuredPrefix ="):]
    prefixes = [int(n) for n in re.findall(r"\(\s*(?:\"\w+\"|Completo)\s*,\s*(\d+)\s*\)", measured[:measured.index("];")])]
    assert len(prefixes) == 4
    for name in ("BAXY_RENEW_KV", "BAXY_RENEW_OUTPUT_CPU", "BAXY_RENEW_CTX"):
        monkeypatch.delenv(name, raising=False)
    for backend in ("cuda", "vulkan", "cpu"):
        assert _context(_command(monkeypatch, tmp_path, backend=backend)) >= max(prefixes) + TURN_ROOM_TOKENS, backend
    assert llm_server.CONTEXT >= max(prefixes) + TURN_ROOM_TOKENS


def test_the_mind_takes_its_backends_context_unless_baxy_renew_ctx_says_another(tmp_path: pathlib.Path, monkeypatch) -> None:
    from baxy_mind import __main__ as sidecar

    given: dict = {}

    class Server:
        def __init__(self, *args, **kwargs) -> None:
            given.update(kwargs)
            raise RuntimeError("stop here")

    monkeypatch.setenv("BAXY_MIND_LLM_GGUF", "model.gguf")
    monkeypatch.setenv("BAXY_MIND_LLAMA_SERVER", str(tmp_path / "llama-server.exe"))
    monkeypatch.setattr(sidecar, "declared_build", lambda server: "b11609")
    monkeypatch.setattr(sidecar, "declared_backend", lambda server, build: "cuda")
    monkeypatch.setattr(sidecar, "LlmServer", Server)
    monkeypatch.delenv("BAXY_RENEW_CTX", raising=False)
    assert sidecar.main() == 2 and given["context"] is None  # LlmServer's default_context
    monkeypatch.setenv("BAXY_RENEW_CTX", "40960")
    assert sidecar.main() == 2 and given["context"] == 40960
