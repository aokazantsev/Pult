# Чек-лист живой проверки

Проходится после обновления Pult или агента (Claude Code, DeepSeek Harness, OpenCode) и перед выпуском. Сначала
проверки без человека: сломанное там не стоит проверять руками. Потом проверки с окнами агентов и телефоном. Записать
версии агентов (`desktop/Pult.exe status`, `agents`; у Claude Code — в приложении) и итог каждого пункта. Нашёлся новый вид
поломки — пункт добавляется сюда.

## 0. Свежая сборка

Команды чек-листа — из корня репозитория, в Git Bash.

- `desktop/Pult.exe exit`, `cmd //c 'desktop\build.cmd nostart'`, `desktop/Pult.exe start`: плагины новой версии Pult
  пишет при запуске сам.
- Плагины не подключены (`desktop/Pult.exe status`, `agent_setup`) — `desktop/Pult.exe agent connect dsh` и
  `desktop/Pult.exe agent connect opencode`.
- Телефон: из `mobile` — `./gradlew assembleStandardDebug`, APK поставить `adb install -r`
  `app/build/outputs/apk/standard/debug/app-standard-debug.apk`.

## 1. Без человека

Опыты с агентами работают на копии с поддельной моделью: рабочие настройки
и треды не трогают ([`experiments/agents`](../experiments/agents/README.md)); порты 47710–47713 свободны.

| № | Что сделать | Что увидеть |
|---|---|---|
| А1 | `cmd //c 'desktop\tests\run.cmd'` и `cmd //c 'desktop\tests\run.cmd x86'` (нужен Node.js 24) | тесты плагинов на Node и тесты C# без упавших |
| А2 | `python -m unittest discover -s tests -t .` из `server` | без упавших |
| А3 | `python vectors/agent.py`, `python vectors/messages.py`, `python vectors/tasks.py` из `protocol` | код 0 |
| А4 | `./gradlew testAndroidHostTest testStandardDebugUnitTest` из `mobile` | `BUILD SUCCESSFUL` |
| А5 | `python experiments/agents/dsh.py`, затем `node experiments/agents/dsh_plugin.mjs <python>` | все проверки `ok` |
| А6 | `node experiments/agents/opencode_plugin.mjs <python>` | все проверки `ok` |
| А7 | `desktop/Pult.exe status` | `agent_setup` у `dsh` и `opencode` — `connected` |

## 2. Подготовка к живой проверке

- **Папки проверки** (в git не входят, создаются один раз):
  - Claude Code — `experiments/hooks/desktop-lab` с `.claude/settings.local.json` из
    [`desktop/README.md`](../desktop/README.md#хуки-claude-code); режим разрешений — «Вручную»;
  - DeepSeek Harness — `experiments/agents/lab/live`;
  - OpenCode — `experiments/agents/lab/opencode-live` с `opencode.json`, который спрашивает разрешение на каждую команду:
    `{ "permissions": [{ "action": "shell", "resource": "*", "effect": "ask" }] }`.
- **Телефон** сопряжён с тремя папками проверки: окно «Подключить телефон…», на отладочной сборке без камеры —
  [`ADB-PAIRING.md`](ADB-PAIRING.md).
- В каждой папке — новый тред в окне агента. Тред виден на телефоне со своего первого сообщения после сопряжения.

### Тексты

Писать в тред с телефона или в окне агента; `<файл>` — любое новое имя.

| Что вызвать | Claude Code | DeepSeek Harness | OpenCode |
|---|---|---|---|
| разрешение | `Без чтения файлов сразу выполни в Bash: mkdir <файл>` | `Без чтения файлов и правил сразу вызови инструмент pwsh с командой echo <файл>, sandbox_permissions danger-full-access, justification «проверка Pult»` | `Без чтения файлов и правил сразу вызови инструмент shell с командой: echo <файл>` |
| вопрос | `Без чтения файлов сразу задай мне вопрос инструментом AskUserQuestion: «Какой цвет?», варианты «Красный» и «Синий». Потом напиши, что я выбрал.` | то же с инструментом `ask_user_question` | то же с инструментом `question` |
| долгая команда | — | `Без чтения файлов и правил сразу выполни командой: ping -n 120 127.0.0.1` | `Без чтения файлов и правил сразу вызови инструмент shell с командой: ping -n 120 127.0.0.1` |
| простой ход | `Ответь одним словом: готов` | то же | то же |

Для остановки идущей команды: сначала «Разрешить» (если спросили), дождаться, что команда идёт, потом останавливать.
Остановка до «Разрешить» снимает только запрос.

## 3. С окнами и телефоном

Агенты: CC — Claude Code, DSH — DeepSeek Harness, OC — OpenCode.

| № | Агенты | Что сделать | Что увидеть |
|---|---|---|---|
| Л1 | все три | три треда одновременно, в каждом простой ход | в списке телефона три треда, у всех папка, у тредов DSH и OpenCode — ещё имя агента (у Claude Code имени нет); статус «закончил» |
| Л2 | все три | в каждом треде вызвать разрешение и не отвечать | на телефоне три карточки; в треде — только своя; у трёх тредов «ждёт действия»; в окнах агентов стоят те же запросы |
| Л3 | все три | ответить на карточки по одной с телефона | команда выполнена в своём треде и только в нём, карточка в окне агента закрылась |
| Л4 | все три | вопрос с вариантами, ответить с телефона | агент называет выбранный вариант |
| Л5 | все три | разрешение, ответить в окне агента | карточка на телефоне — «решено на ПК» |
| Л6 | OC | разрешение, «Отклонить» на телефоне | команда не выполнена, тред «закончил» |
| Л7 | DSH | разрешение, «Отклонить» на телефоне | команда не выполнена, ход идёт дальше, поле причины отказа нет |
| Л8 | CC | простой ход; дождаться карточки окна текста, отправить текст | агент продолжил с этим текстом; поля ввода внизу треда и «Остановить» у треда нет |
| Л9 | DSH, OC | текст в поле внизу простаивающего треда | ход начался, текст в ленте и в окне агента один раз |
| Л10 | DSH, OC | долгая команда, «Разрешить», «Остановить» на телефоне | команда прервана, тред «закончил» |
| Л11 | DSH, OC | долгая команда, «Разрешить», остановить кнопкой в окне агента | телефон показывает «закончил», «Остановить» пропала |
| Л12 | CC | долгий ход или открытый запрос, «Стоп» в окне | телефон сразу показывает «закончил», карточка закрыта |
| Л13 | все три | в трее «управление с ПК» (`desktop/Pult.exe mode pc`), вызвать разрешение | карточки на телефоне нет, поля ввода и «Остановить» нет; запрос стоит в окне |
| Л14 | все три | вернуть «управление с телефона» (`mode phone`) | запрос DSH и OpenCode, ещё стоящий в окне, появился карточкой и отвечается; запрос Claude Code остаётся только в окне |
| Л15 | все три | открыть запросы, `desktop/Pult.exe exit`, затем `desktop/Pult.exe start` | пара и треды на месте; у DSH и OpenCode карточка вернулась новой, ответ доходит; запрос Claude Code — в окне агента |
| Л16 | все три | с открытым запросом закрыть приложение на телефоне (смахнуть из «Недавних»), открыть снова | треды, ленты и открытые карточки на месте, без повторов |
| Л17 | все три | за время проверки смотреть на значок и подсветку AgentGlow, если он стоит | показывает состояния тредов как без Pult |

После проверки: вернуть режим «с телефона», разорвать сессию или оставить сопряжение по решению владельца.

## 4. Эталонный путь: задача другому агенту

`Pult.exe task` даёт задачу DeepSeek Harness (`dsh`) или OpenCode (`opencode`) и забирает ответ ([`CONTROL.md`](CONTROL.md#задача-другому-агенту)).
Путь проходится после каждого обновления агента, для обоих; версии — в `desktop/Pult.exe status`, `agents`. Каждый пункт — новая задача
и новый тред у агента, модель — его обычная, одна задача стоит до 40 тысяч токенов на входе.

**Перед началом.** Оба агента открыты, в OpenCode открыта хотя бы одна папка, `Pult.exe` запущен: в `status` у записей `dsh` и `opencode`
в `can` есть `create`. Телефон сопряжён с папкой проверки, он нужен для П5, П7 и последней строки П9. Выполнить один раз в Git Bash из корня репозитория, окно не
закрывать:

```bash
R=$PWD; X=$R/desktop/Pult.exe; W=$(cygpath -u "$USERPROFILE")/pult-check; WM=$(cygpath -m "$W")
mkdir -p "$W"/{in,out,work,ask,fresh} && cd "$W"
echo '{ "permissions": [{ "action": "shell", "resource": "*", "effect": "ask" }] }' > ask/opencode.json
printf 'Без чтения правил создай в текущей папке файл hello.txt со словом «привет» и ответь одним предложением, что сделал.' > in/simple.md
{ echo 'Без чтения правил прочитай файл data.txt в текущей папке и напиши report.md: код из data.txt и номер последней строки списка ниже. Повтори их в ответе.'; for i in $(seq 1 1200); do echo "Строка $i: контрольная запись списка."; done; } > in/big.md
echo 'код-7319' > work/data.txt
printf 'Без чтения правил и файлов сразу вызови инструмент shell с командой mkdir asked, потом ответь: готово.' > in/ask-opencode.md
printf 'Без чтения правил и файлов сразу вызови инструмент pwsh с командой mkdir asked, sandbox_permissions danger-full-access, justification «проверка». Потом ответь: готово.' > in/ask-dsh.md
printf 'Без чтения правил и файлов запусти ФОНОВОЙ задачей команду ping -n 150 127.0.0.1 и сразу ответь: запустил. Когда она закончится, создай файл late.txt.' > in/background.md
printf 'Без чтения правил и файлов выполни ping -n 35 127.0.0.1, дождись конца и ответь: дождался.' > in/long.md
task() { n=$1; shift; "$X" task run "$@" --out "$WM/out/$n"; echo "$n: код $?"; }
```

В командах ниже `$A` — `dsh` или `opencode`: `A=dsh`, пройти П2–П8, затем `rm -rf work/hello.txt work/report.md work/late.txt ask/asked` и то же с `A=opencode`; П1 и П9 — по одному разу. Имя после `task` — папка итога в `out`; у каждой задачи своя.

| № | Что сделать | Успех |
|---|---|---|
| П1 | `(cd "$R/experiments/client" && python -u opencode.py)`, `(cd "$R/experiments/client" && python -u dsh.py)` (копии агентов, поддельная модель; можно одновременно, 1–3 мин). На новой машине до `dsh.py` один раз `(cd "$R" && python experiments/agents/dsh.py)` | в обоих «не прошло: ничего», код 0 |
| П2 | `task p2-$A --agent $A --prompt-file in/simple.md --cwd "$WM/work"` | код 0; в `out/p2-$A` четыре файла: `prompt.md`, `answer.md`, `events.jsonl`, `result.json`; `work/hello.txt` создан; тред виден в окне агента |
| П3 | `task p3-$A --agent $A --prompt-file in/big.md --cwd "$WM/work"` | код 0; в `answer.md` и `work/report.md` — `код-7319` и `1200`; в `events.jsonl` есть чтение `data.txt` |
| П4 | `task p4a-$A --agent $A --prompt-file in/simple.md --cwd 'D:\no-such'`; затем `task p4b-$A --agent $A --prompt-file in/simple.md --cwd "$WM/work" --model no/such`; для OpenCode ещё раз `p4c` с `--cwd "$WM/fresh"` — папкой, которую он не открывал | папка — код 2, `reason` `folder`; модель — код 2, `reason` `model`; `p4c` — код 1, `error` `provider.no-route` |
| П5 | `task p5-$A --agent $A --prompt-file in/ask-$A.md --cwd "$WM/ask" --mode ask`; на телефоне открыть тред с пометкой «ждёт действия» (новые треды — внизу списка), «Разрешить» | до ответа команда ждёт, потом код 0; папка `ask/asked` создана |
| П6 | `task p6a-$A --agent $A --prompt-file in/ask-$A.md --cwd "$WM/ask" --mode ask --timeout 60`, не отвечать; `task p6b-$A --agent $A --prompt-file in/background.md --cwd "$WM/work" --timeout 60` | оба — код 1, `status` `timeout`, через 60–75 с; запрос в окне агента снят, процесса `ping` нет, через 3 мин `work/late.txt` не появился |
| П7 | `task p7-$A --agent $A --prompt-file in/long.md --cwd "$WM/work"`; пока идёт, на телефоне «Настройка» → «Отвязать». После проверки сопрячь телефон с папкой проверки заново | код 0, `answer.md` — «дождался»; в `status` `relay.paired` — `false`, `client.paired` — `true` |
| П8 | закрыть программу агента целиком, а после пункта открыть снова (у OpenCode после закрытия окна — ещё `opencode-cli.exe service stop` из папки его установки: фоновый сервер принимает задачи и без окна); `task p8-$A --agent $A --prompt-file in/simple.md --cwd "$WM/work"`; затем `"$X" task wait <task из out/p7-$A/result.json> --out "$WM/out/p8w-$A"` | первая — код 3, `reason` `no_agent`, за несколько секунд; `wait` — код 0, ответ тот же. Папка у `wait` обязательно новая: в прежней он печатает готовый итог, не спросив Pult |
| П9 | оба агента открыты; попросить агента выполнить команду ниже: DSH — для `opencode`, OpenCode — для `dsh`; дать это задание через `task` или в окне | вложенная задача — код 0 |

Команда для П9 (PowerShell; пути — свои):

```powershell
[Console]::OutputEncoding = [Text.Encoding]::UTF8; & '<папка Pult>\Pult.exe' task run --agent opencode --prompt-file <папка>\in\simple.md --cwd <папка>\work --out <папка>\out\p9 | Out-String; $LASTEXITCODE
```

DSH в режиме «спрашивать» (`--mode ask`) проверить дважды: без `sandbox_permissions` — вложенная команда сразу даёт код 3 (песочница не пускает к
`Pult.exe`); с `sandbox_permissions: danger-full-access` и ответом «Разрешить» на телефоне — код 0.

**После.** Убрать `$W`, треды проверки в окнах агентов удалить или оставить, телефон отвязать, если папка проверки больше не нужна. Код 3 там, где его не ждали, — причина в `message`
и в `desktop/Pult.exe log`.

| Дата | Агенты | Итог |
|---|---|---|
| 27.12.2026 | OpenCode 2.6.7, DSH 0.3.0-rc.5 | П1–П9 пройдены у обоих; найдены и исправлены F-54, F-55 |
