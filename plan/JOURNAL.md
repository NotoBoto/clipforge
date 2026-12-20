# Журнал сессий

Что сделала каждая сессия: что проверено, что отложено, ссылки на PR. Читать при старте сессии **не нужно**: текущее состояние — в `plan/PROGRESS.md`, решения — в `plan/DECISIONS.md`. Новые записи — в конец.

### 20.12.2026 — концепция и порядок работы
- Прочитана концепция пользователя от 18.12.2026 (PDF «ClipForge — концепция проекта»); доработанная версия — `docs/CONCEPT.md`: решённое отделено от предложенного.
- Из Mnemos перенесён порядок работы: `CLAUDE.md`, `plan/` (README, DISPATCHER, REVIEWER, REVIEW_CHECKLIST, PROCEDURES, файлы состояния), агенты `.claude/agents/`, хуки `.githooks/`, `tools/` (pr_rules, merge, cleanup, ci_changes с тестом, usage_report, ci_report), CI (`Changes`, gitleaks, `PR rules`), gitleaks, `.gitignore`.
- Проверено: `sh tools/test/ci_changes_test.sh` проходит; `tools/pr_rules.sh` на примерах. Не проверено: CI на GitHub (репозитория ещё нет), `merge.ps1` и `cleanup.ps1` (нужен PR).
- Окружение ПК: git, GitHub CLI (вход выполнен), .NET SDK 10.0.102, Python 3.14, FFmpeg 9.0, Node 26, gitleaks 8.30.1.
- Сделано: локальный git-репозиторий (`main`), хуки включены. Не сделано: первый коммит и репозиторий на GitHub — ждут «да».
