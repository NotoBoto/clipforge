# ClipForge

Рабочее название. Приложение для Windows: следит за Twitch-каналами, находит интересные моменты, монтирует вертикальные клипы и ставит их в очередь публикации.

Статус: пустое приложение (окно без функций), дальше — этап 2.

Нужны Windows, .NET SDK 10 и Python 3.12 или новее (`python` в PATH: его запускают и тесты C#). Команды — из корня репозитория:

- собрать: `dotnet build ClipForge.slnx`
- запустить: `dotnet run --project src/ClipForge.App`
- проверить: `dotnet test ClipForge.slnx` и `dotnet format ClipForge.slnx --verify-no-changes --exclude third_party/`
- проверить Python: `C:\dev\clipforge-data\tools\worker-venv\Scripts\python -m unittest discover -s worker/tests` (окружение ставится по `worker/requirements.txt`, нужен и `ffmpeg` в PATH), `python -m ruff check worker` и `python -m ruff format --check worker` (`ruff` ставится из `worker/requirements-dev.txt`)
- включить хуки в новом клоне: `git config core.hooksPath .githooks`

- Что это и что решено — [docs/CONCEPT.md](docs/CONCEPT.md)
- План этапов — [docs/DEV_PLAN.md](docs/DEV_PLAN.md)
- Где мы сейчас — [plan/PROGRESS.md](plan/PROGRESS.md)
- Как идёт работа — [plan/README.md](plan/README.md)
