"""VOZ_INTERRUMPIR, paso 3: el detector de activación encendido MIENTRAS BAXY HABLA, sobre la señal ya cancelada.

Herramienta de medida, no producto: nada de aquí lo importa la mente. Usa las piezas del producto de la rama
(voice.load_wake, wake_gain, el primer del detector, voice_echo.EchoCanceller y la comprobación F44 sobre la referencia)
tal cual; sólo cambia que el detector oye también cuando BAXY habla (hoy voice.py:1252 no le da esos bloques).

    <python del runtime> -X utf8 scripts/voice/medir_interrumpir.py voz DIR [--textos F.json --desde I --hasta J]
        Las respuestas de BAXY (TEXTOS, o la lista JSON de F.json, de I a J) con su voz (BAXY_RENEW_TTS_DIR):
        DIR/voz/NN.wav a 44,1 kHz (para el altavoz) y DIR/voz/NN.16k.wav. Nada suena.
    ... simular DIR [--eco-db -26] [--retardo-ms 40] [--rt60 0.35] [--saturacion 1.8] [--drr-db 6]
        Sin altavoz (tanda 0 en el PC): por cada voz, el micrófono = voz por un altavoz algo saturado y una sala
        sintética (retardo, cola exponencial) + ruido de sala; la referencia = la voz tal cual. DIR/pares/NN.{mic,ref}.wav.
    ... grabar DIR [--entre-s 1.5]
        En el equipo con altavoz y micrófono (notebook): cada voz suena por la salida predeterminada mientras se guardan,
        bloque a bloque y como los toma el producto, el micrófono crudo y la referencia del loopback (voice_echo.Loopback).
        DIR/pares/NN.{mic,ref}.wav. Graba la sala: el audio se queda en DIR, fuera del repositorio.
    ... medir DIR --wak1 CORPUS [--brazos crudo,aec,aec_f44] [--cada-s 9] [--max-pares N] [--desde I --hasta J]
        [--ser-db X] [--semilla N] [--salida F.json]
        Cada par en un flujo seguido (un solo AEC3 abierto, como el producto): sin «Baxy» encima (falsos disparos por
        minuto de habla propia) y con positivos seguros de WAK1 mezclados en el micrófono cada --cada-s s (aciertos y
        ms desde el principio de la palabra hasta el disparo). Brazos: crudo (sin AEC), aec (salida lineal de AEC3),
        aec_f44 (y un disparo cuya palabra está en lo que sonó se descarta, como voice.py:_played_it). --ser-db: cada
        positivo se escala para que su segundo con la palabra quede X dB sobre el eco del par (el RMS del micrófono
        mientras BAXY habla); sin él, va a su nivel grabado. --semilla elige otros positivos. --desde/--hasta toman
        los pares I..J-1 (en orden de nombre) para partir un corpus largo en tandas de menos de 5 minutos.

El corpus WAK1 (etiquetas.json + recortes de 5 s con la palabra a 2,0 s) es audio real: se lee donde está y no se copia.
"""
from __future__ import annotations

import argparse
import json
import os
import sys
import threading
import time
import wave
from pathlib import Path

import numpy as np

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
sys.path.insert(0, str(ROOT / "src"))

RATE = 16000
BLOCK = 1600

# Respuestas como las de BAXY (largas, para que haya minutos de habla propia). Dos dicen su nombre: el caso de F44.
TEXTOS = [
    "Claro. Abrí el explorador de archivos en la carpeta de Descargas. Ahí tienes los últimos archivos que bajaste, "
    "ordenados por fecha. Si quieres, puedo buscar uno en particular por su nombre.",
    "Hoy en Santiago va a estar mayormente despejado, con una máxima de veintiocho grados y una mínima de doce. "
    "En la tarde puede haber algo de viento desde el suroeste, así que si sales, lleva algo para abrigarte en la noche.",
    "Soy Baxy, tu asistente en este computador. Puedo abrir programas, buscar archivos, cambiar ajustes como el volumen "
    "o el brillo, y responder preguntas. Todo lo que oigo se queda en este equipo.",
    "Listo, subí el volumen al setenta por ciento. Si todavía se escucha bajo, puede ser el volumen de la aplicación "
    "que está sonando; en ese caso lo puedo revisar en el mezclador de volumen.",
    "Encontré tres documentos con ese nombre. El más reciente es de ayer, en la carpeta de Documentos, y pesa dos "
    "megabytes. Los otros dos están en el escritorio y son de la semana pasada. ¿Cuál quieres que abra?",
    "La fotosíntesis es el proceso con el que las plantas transforman la luz del sol, el agua y el dióxido de carbono "
    "en azúcares que les sirven de alimento. Como resultado, liberan oxígeno al aire, que es el que respiramos.",
    "Tu computador tiene dieciséis gigas de memoria y ahora mismo está usando un poco más de la mitad. El programa que "
    "más ocupa es el navegador, con varias pestañas abiertas. Si notas que va lento, cerrar algunas ayuda bastante.",
    "Para tomar una captura de pantalla puedes apretar la tecla de Windows, mayúscula y la letra ese al mismo tiempo. "
    "Se abre una barra arriba donde eliges si quieres capturar una parte, una ventana o la pantalla completa.",
    "Te recuerdo que a las cinco de la tarde tienes la reunión con el equipo de ventas. Faltan unos cuarenta minutos. "
    "Si quieres, te aviso diez minutos antes para que alcances a prepararte.",
    "Si me necesitas, sólo di Baxy y te escucho. También puedes escribirme en la ventana de chat si estás en un lugar "
    "con mucho ruido o prefieres no hablar en voz alta.",
    "Cerré las tres ventanas del navegador que estaban abiertas. No había nada descargándose, así que no se perdió "
    "nada. La próxima vez que lo abras, te va a ofrecer restaurar las pestañas.",
    "Un kilómetro tiene mil metros, y una milla son más o menos mil seiscientos nueve metros. Así que cinco kilómetros "
    "son un poco más de tres millas, que es la distancia típica de una carrera corta de fin de semana.",
]


def write_wav(path: Path, audio: np.ndarray, rate: int) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    with wave.open(str(path), "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(rate)
        w.writeframes((np.clip(audio, -1, 1) * 32767).astype("<i2").tobytes())


def read_wav(path: Path) -> tuple[np.ndarray, int]:
    with wave.open(str(path), "rb") as w:
        rate, data = w.getframerate(), w.readframes(w.getnframes())
        assert w.getnchannels() == 1 and w.getsampwidth() == 2, path
    return np.frombuffer(data, "<i2").astype(np.float32) / 32768, rate


def resample(audio: np.ndarray, rate_in: int, rate_out: int) -> np.ndarray:
    from math import gcd

    from scipy.signal import resample_poly
    g = gcd(rate_in, rate_out)
    return resample_poly(audio, rate_out // g, rate_in // g).astype(np.float32)


# --- voz ------------------------------------------------------------------------------------------------------------

def cmd_voz(work: Path, textos: Path | None, desde: int, hasta: int | None) -> None:
    from baxy_mind.speech_text import Utterance
    from baxy_mind.voice_output import Speech
    speech = Speech(lambda _s: None, lambda *_a: None)
    speech._ready.wait(120)
    if speech.failure:
        raise SystemExit(f"voz: {speech.failure}")
    texts = json.loads(textos.read_bytes()) if textos else TEXTOS
    for n in range(desde, min(len(texts), hasta if hasta is not None else len(texts))):
        text = texts[n]
        said = Utterance(text, "es")
        takes = speech._takes(speech._units(said), said)
        audio = np.concatenate([speech._synthesize(Utterance(take, "es")) for take in takes])
        write_wav(work / "voz" / f"{n:03d}.wav", audio, speech.rate)
        write_wav(work / "voz" / f"{n:03d}.16k.wav", resample(audio, speech.rate, RATE), RATE)
        print(f"voz {n:03d}: {len(audio) / speech.rate:.1f} s", flush=True)
    speech.close()


# --- simular --------------------------------------------------------------------------------------------------------

def cmd_simular(work: Path, eco_db: float, retardo_ms: float, rt60: float, saturacion: float,
                drr_db: float) -> None:
    from scipy.signal import fftconvolve
    rng = np.random.default_rng(1)
    n = int(rt60 * RATE)
    tail = rng.standard_normal(n) * np.exp(-6.9 * np.arange(n) / n)  # -60 dB en rt60
    rir = np.zeros(int(retardo_ms / 1000 * RATE) + n, np.float32)
    rir[int(retardo_ms / 1000 * RATE)] = 1.0
    tail = tail[:-40] * np.sqrt(10 ** (-drr_db / 10) / float(np.sum(tail[:-40] ** 2)))  # directo/cola = drr_db
    rir[int(retardo_ms / 1000 * RATE) + 40:] += tail.astype(np.float32)
    for path in sorted((work / "voz").glob("*.16k.wav")):
        voz, _ = read_wav(path)
        ref = np.concatenate([np.zeros(RATE, np.float32), voz, np.zeros(RATE, np.float32)])
        # un altavoz de portátil que satura (0: lineal); lo no lineal es lo que la salida lineal de AEC3 no quita
        played = np.tanh(saturacion * ref) / saturacion if saturacion else ref
        echo = fftconvolve(played, rir)[:len(ref)].astype(np.float32)
        rms = float(np.sqrt(np.mean(echo[echo != 0] ** 2)))
        echo *= np.float32(10 ** (eco_db / 20) / max(rms, 1e-9))
        mic = echo + (rng.standard_normal(len(ref)) * 10 ** (-55 / 20)).astype(np.float32)
        stem = path.name.split(".")[0]
        write_wav(work / "pares" / f"{stem}.mic.wav", mic, RATE)
        write_wav(work / "pares" / f"{stem}.ref.wav", ref, RATE)
        (work / "pares" / f"{stem}.json").write_text(json.dumps(
            {"habla": [[1.0, 1.0 + len(voz) / RATE]], "como": "simulado", "eco_db": eco_db, "retardo_ms": retardo_ms,
             "rt60": rt60, "saturacion": saturacion,
             "drr_db": drr_db}), encoding="utf-8")
        print(f"par {stem}: {len(ref) / RATE:.1f} s")


# --- grabar ---------------------------------------------------------------------------------------------------------

def cmd_grabar(work: Path, entre_s: float) -> None:
    import sounddevice as sd

    from baxy_mind import voice_echo
    for path in sorted(p for p in (work / "voz").glob("*.wav") if not p.name.endswith(".16k.wav")):
        voz, rate = read_wav(path)
        loop = voice_echo.Loopback(RATE)
        mic_blocks: list[np.ndarray] = []
        ref_blocks: list[np.ndarray] = []
        lock = threading.Lock()

        def callback(indata, _frames, _when, _status) -> None:
            block = np.array(indata[:, 0], dtype=np.float32, copy=True)
            far = loop.take(len(block))  # lo mismo que EchoCanceller pide en el callback del producto
            with lock:
                mic_blocks.append(block)
                ref_blocks.append(np.asarray(far, np.float32).copy())

        stream = sd.InputStream(samplerate=RATE, channels=1, dtype="float32", blocksize=BLOCK, callback=callback)
        stream.start()
        try:
            time.sleep(entre_s)
            start = len(mic_blocks) * BLOCK / RATE
            sd.play(voz, rate, blocking=True)
            end = len(mic_blocks) * BLOCK / RATE
            time.sleep(entre_s)
        finally:
            stream.stop()
            stream.close()
            loop.close()
        with lock:
            mic, ref = np.concatenate(mic_blocks), np.concatenate(ref_blocks)
        stem = path.stem
        write_wav(work / "pares" / f"{stem}.mic.wav", mic, RATE)
        write_wav(work / "pares" / f"{stem}.ref.wav", ref, RATE)
        (work / "pares" / f"{stem}.json").write_text(json.dumps(
            {"habla": [[round(start, 2), round(end, 2)]], "como": "grabado", "salida": loop.name}), encoding="utf-8")
        print(f"par {stem}: {len(mic) / RATE:.1f} s, ref pico {float(np.max(np.abs(ref))):.3f}, "
              f"mic pico {float(np.max(np.abs(mic))):.3f}")


# --- medir ----------------------------------------------------------------------------------------------------------

def positivos(corpus: Path) -> list[tuple[str, np.ndarray]]:
    tags = json.loads((corpus / "etiquetas.json").read_bytes())
    out = []
    for e in tags["eventos"]:
        if e["tipo"] == "nombre" and e["seguro"] and e.get("recorte"):
            clip, _ = read_wav(corpus / "recortes" / e["recorte"])
            out.append((e["recorte"], clip))
    return out


class Flujo:
    """Un brazo sobre un flujo seguido: el detector del producto (con su ganancia) sobre lo que el brazo oye, y F44."""

    def __init__(self, brazo: str, wake_dir: Path) -> None:
        from baxy_mind import voice, voice_echo
        self.voice, self.voice_echo = voice, voice_echo
        self.brazo = brazo
        self.det = voice.load_wake(wake_dir)
        self.twin = self.det.twin()
        self.peak = 0.0
        self.played: list[np.ndarray] = []
        self.heard = 0
        self.disparos: list[dict] = []
        self.ref_iter: list[np.ndarray] = []
        self.aec = None
        if brazo != "crudo":
            self.aec = voice_echo.EchoCanceller(RATE, self._ref)
        self._next_ref: np.ndarray | None = None
        self.det.reset()

    def _ref(self, count: int) -> np.ndarray:
        assert self._next_ref is not None and len(self._next_ref) == count
        return self._next_ref

    def bloque(self, mic: np.ndarray, ref: np.ndarray) -> None:
        self._next_ref = ref
        heard = self.aec(mic) if self.aec is not None else mic
        self.played.append(ref)
        self.heard += len(mic)
        self.peak, raised = self.voice.wake_gain(self.peak, heard)
        for d in self.det.accept(raised):
            self.disparos.append({"t": round(float(d.time_s), 3), "p": round(float(d.probability), 3),
                                  "al_oir": self.heard / RATE})

    def f44(self, disparo: dict) -> bool:
        """voice.py:_played_it: ¿estaba la palabra en lo que sonó? Con la referencia hasta played_hold después."""
        ve = self.voice_echo
        hold = getattr(self.det, "played_hold_s", ve.PLAYED_HOLD_S)
        played = np.concatenate(self.played)
        end = min(len(played), int((disparo["al_oir"] + hold) * RATE))
        far = played[max(0, end - int((ve.PLAYED_BACK_S + hold) * RATE)):end]
        if not far.any():
            return False
        word_at = disparo["t"] - (end - len(far)) / RATE
        self.twin.reset()
        raised = far * np.float32(self.voice.WAKE_TARGET / max(float(np.max(np.abs(far))), 1e-9))
        return any(abs(d.time_s - word_at) <= ve.PLAYED_NEAR_S
                   for at in range(0, len(raised) - BLOCK + 1, BLOCK) for d in self.twin.accept(raised[at:at + BLOCK]))


def cmd_medir(work: Path, corpus: Path, brazos: list[str], cada_s: float, max_pares: int | None, salida: Path,
              ser_db: float | None, semilla: int, desde: int = 0, hasta: int | None = None) -> None:
    wake_dir = Path(os.environ["BAXY_RENEW_WAKE_DIR"])
    pares = sorted((work / "pares").glob("*.json"))[desde:hasta][:max_pares]
    pos = positivos(corpus)
    rng = np.random.default_rng(7 + semilla)
    order = rng.permutation(len(pos))
    k = 0
    tandas = []  # (nombre, mic, ref, habla, palabras[(t, recorte)])
    for p in pares:
        meta = json.loads(p.read_bytes())
        mic, _ = read_wav(p.parent / f"{p.stem}.mic.wav")
        ref, _ = read_wav(p.parent / f"{p.stem}.ref.wav")
        n = min(len(mic), len(ref)) // BLOCK * BLOCK
        mic, ref = mic[:n], ref[:n]
        a, b = meta["habla"][0]
        eco_rms = float(np.sqrt(np.mean(mic[int(a * RATE):int(b * RATE)] ** 2)))
        tandas.append((p.stem, "sin", mic, ref, (a, b), []))
        mixed = mic.copy()
        words = []
        at = a + 0.5
        while at + 5.0 <= b + 1.0 and at + 5.0 <= n / RATE:
            name, clip = pos[order[k % len(pos)]]
            k += 1
            if ser_db is not None:
                word_rms = float(np.sqrt(np.mean(clip[2 * RATE:3 * RATE] ** 2)))
                clip = clip * np.float32(eco_rms * 10 ** (ser_db / 20) / max(word_rms, 1e-9))
            i = int(at * RATE)
            mixed[i:i + len(clip)] += clip[:len(mixed) - i]
            words.append((round(at + 2.0, 3), name))
            at += cada_s
        tandas.append((p.stem, "con", mixed, ref, (a, b), words))
    result = {"pares": len(pares), "desde": desde, "positivos_usados": k, "ser_db": ser_db, "semilla": semilla, "brazos": {}}
    for brazo in brazos:
        t0 = time.perf_counter()
        flujo = Flujo(brazo.replace("_f44", ""), wake_dir)
        offset = 0.0
        habla_s = 0.0
        falsos, falsos_f44, aciertos, aciertos_f44, lags, puestos = [], 0, 0, 0, [], 0
        for stem, kind, mic, ref, (a, b), words in tandas:
            before = len(flujo.disparos)
            for i in range(0, len(mic), BLOCK):
                flujo.bloque(mic[i:i + BLOCK], ref[i:i + BLOCK])
            new = flujo.disparos[before:]
            for d in new:
                d["rel"] = round(d["t"] - offset, 3)
                d["f44"] = flujo.f44(d) if brazo.endswith("_f44") else None
            if kind == "sin":
                habla_s += b - a
                for d in new:
                    if a - 0.5 <= d["rel"] <= b + 1.5:
                        falsos.append({"par": stem, **d})
                        falsos_f44 += bool(d["f44"])
            else:
                puestos += len(words)
                for t, name in words:
                    hit = [d for d in new if -0.3 <= d["rel"] - t <= 2.5]
                    if hit:
                        aciertos += 1
                        lags.append(hit[0]["rel"] - t)
                        aciertos_f44 += 0 if hit[0]["f44"] else 1
            offset += len(mic) / RATE
        r = {"habla_propia_min": round(habla_s / 60, 2), "falsos": len(falsos),
             "falsos_por_min": round(len(falsos) / max(habla_s / 60, 1e-9), 3),
             "positivos": puestos, "aciertos": aciertos,
             "lag_ms_p50": round(1000 * float(np.median(lags))) if lags else None,
             "lag_ms_p90": round(1000 * float(np.percentile(lags, 90))) if lags else None,
             "falsos_detalle": falsos, "seg": round(time.perf_counter() - t0, 1)}
        if brazo.endswith("_f44"):
            r["falsos_tras_f44"] = len(falsos) - falsos_f44
            r["aciertos_tras_f44"] = aciertos_f44
        result["brazos"][brazo] = r
        print(brazo, {x: y for x, y in r.items() if x != "falsos_detalle"}, flush=True)
    salida.parent.mkdir(parents=True, exist_ok=True)
    salida.write_text(json.dumps(result, ensure_ascii=False, indent=1), encoding="utf-8")


def main() -> None:
    ap = argparse.ArgumentParser()
    sub = ap.add_subparsers(dest="cmd", required=True)
    s = sub.add_parser("voz")
    s.add_argument("dir", type=Path)
    s.add_argument("--textos", type=Path)
    s.add_argument("--desde", type=int, default=0)
    s.add_argument("--hasta", type=int)
    s = sub.add_parser("simular")
    s.add_argument("dir", type=Path)
    s.add_argument("--eco-db", type=float, default=-26.0)
    s.add_argument("--retardo-ms", type=float, default=40.0)
    s.add_argument("--rt60", type=float, default=0.35)
    s.add_argument("--saturacion", type=float, default=1.8)
    s.add_argument("--drr-db", type=float, default=6.0)
    s = sub.add_parser("grabar")
    s.add_argument("dir", type=Path)
    s.add_argument("--entre-s", type=float, default=1.5)
    s = sub.add_parser("medir")
    s.add_argument("dir", type=Path)
    s.add_argument("--wak1", type=Path, required=True)
    s.add_argument("--brazos", default="crudo,aec,aec_f44")
    s.add_argument("--cada-s", type=float, default=9.0)
    s.add_argument("--max-pares", type=int)
    s.add_argument("--desde", type=int, default=0)
    s.add_argument("--hasta", type=int)
    s.add_argument("--salida", type=Path)
    s.add_argument("--ser-db", type=float)
    s.add_argument("--semilla", type=int, default=0)
    a = ap.parse_args()
    if a.cmd == "voz":
        cmd_voz(a.dir, a.textos, a.desde, a.hasta)
    elif a.cmd == "simular":
        cmd_simular(a.dir, a.eco_db, a.retardo_ms, a.rt60, a.saturacion, a.drr_db)
    elif a.cmd == "grabar":
        cmd_grabar(a.dir, a.entre_s)
    else:
        cmd_medir(a.dir, a.wak1, a.brazos.split(","), a.cada_s, a.max_pares, a.salida or a.dir / "medir.json", a.ser_db,
                  a.semilla, a.desde, a.hasta)


if __name__ == "__main__":
    main()
