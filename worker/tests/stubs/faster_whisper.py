"""Stands for faster_whisper in the tests of the engine: the words are the settings the step came with."""

from types import SimpleNamespace


def WhisperModel(folder, **settings):
    return f"{folder}|{settings['compute_type']}"


class BatchedInferencePipeline:
    def __init__(self, model):
        self.model = model

    def transcribe(self, audio, batch_size, language, **_):
        said = f"{self.model}|{batch_size}|{language}|{len(audio) / 16000:.0f}"
        words = [
            SimpleNamespace(start=2, end=2.5, word=" слово,", probability=1),
            SimpleNamespace(start=30, end=31, word=f" {said}", probability=1),
        ]
        return iter([SimpleNamespace(start=2, end=31, text=said, words=words)]), None
