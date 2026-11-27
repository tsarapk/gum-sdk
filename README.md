# GUM .NET SDK

Клиент платформы GUM для игр. SDK берёт на себя всю рутину: сессию между запусками, токены, соединение,
переподключение и синхронизацию комнаты. Игре остаётся только игровая логика.

**GUM — доверенная сторона.** Каждое изменение состояния проверяется на сервере по правилам шаблона комнаты
из панели, поэтому отдельный игровой сервер не нужен.

```csharp
using GUM.SDK;

var gum = new GUMClient("http://localhost:3000", "gum_...");   // gateway и клиентский ключ проекта

await gum.Login();                          // тот же игрок, что и в прошлый запуск (или новый гость)
var room = await gum.JoinRoom("duel");      // свободная комната типа duel, новая — или подбор, если duel — очередь

await room.SendEvent("money", -10);         // GUM проверит правила, применит и сообщит всем
await room.SendEvent("ready", true);

label.Text = room.Me.Get<int>("money").ToString();              // UI читает живую модель — без опроса
foreach (var p in room.Players)
    Draw(p.Name, p.Get<int>("money"), p.Get<bool>("ready"));
```

Полная документация — [`docs/GUM/SDK.md`](../docs/GUM/SDK.md), правила свойств —
[`docs/GUM/Схема свойств комнат.md`](../docs/GUM/Схема%20свойств%20комнат.md).

---

## Поддерживаемые платформы

Проект `sdk.csproj` собирается сразу под два target framework:

| Target | Для чего | Где работает |
|---|---|---|
| `net10.0` | обычные .NET-приложения: консоль, десктоп, боты, серверы, тесты | Windows, Linux, macOS (x64 / arm64) |
| `netstandard2.1` | Unity 2021.2+, Godot 4 (.NET), любые рантаймы младше .NET 10 | Unity Standalone, Android, iOS, консоли; Godot Desktop/Android |

SDK — чистая управляемая сборка (AnyCPU) без нативного кода, поэтому **одна и та же DLL подходит для всех ОС
и архитектур**. Под конкретную платформу (`win-x64`, `linux-arm64`, `osx-arm64`, `android`…) собирается уже
сама игра.

> **Не поддерживается: Unity WebGL** (и любые браузерные сборки). SDK использует `HttpClient` и
> `System.Net.WebSockets.ClientWebSocket`, которых в WebGL нет.

### Что нужно для сборки

- [.NET SDK 10](https://dotnet.microsoft.com/download) — собирает оба target, в том числе `netstandard2.1`;
- для `build-unity.sh` — `bash` и `zip` (на Windows — Git Bash или WSL, либо команды вручную, см. ниже).

Все команды ниже выполняются из папки `sdk/`.

---

## Сборка

### Обе цели сразу

```sh
dotnet build sdk.csproj -c Release
```

Результат:

```
bin/Release/net10.0/GUM.SDK.dll           (+ .pdb, .xml)
bin/Release/netstandard2.1/GUM.SDK.dll    (+ .pdb, .xml)
```

Только одна цель: `dotnet build sdk.csproj -c Release -f net10.0` (или `-f netstandard2.1`).

### .NET 10 (Windows / Linux / macOS)

**Вариант 1 — ссылка на проект** (удобно, если игра лежит рядом в том же репозитории):

```sh
dotnet add path/to/Game.csproj reference path/to/sdk/sdk.csproj
```

**Вариант 2 — NuGet-пакет** (локальный фид, без публикации в nuget.org):

```sh
dotnet pack sdk.csproj -c Release -o ./nupkg -p:Version=0.1.1
# в проекте игры:
dotnet nuget add source /abs/path/to/sdk/nupkg --name gum-local
dotnet add package GUM.SDK --version 0.1.1
```

Пакет содержит обе сборки (`lib/net10.0` и `lib/netstandard2.1`), NuGet сам выберет подходящую.

**Вариант 3 — DLL напрямую:** добавить `bin/Release/net10.0/GUM.SDK.dll` в проект через `<Reference>`.

Сборка игры под конкретную ОС — обычный `dotnet publish` проекта игры, SDK пересобирать не нужно:

```sh
dotnet publish Game.csproj -c Release -r win-x64     --self-contained
dotnet publish Game.csproj -c Release -r linux-x64   --self-contained
dotnet publish Game.csproj -c Release -r osx-arm64   --self-contained
```

### Unity 2021.2+

Скрипт собирает `netstandard2.1` вместе с зависимостями и упаковывает в UPM-пакет:

```sh
./build-unity.sh           # версия по умолчанию (0.1.1)
./build-unity.sh 0.2.0     # своя версия
```

Результат:

```
dist/unity/com.gum.sdk/                 UPM-пакет
    package.json
    Runtime/link.xml                    защита от вырезания кода IL2CPP
    Runtime/Plugins/GUM.SDK.dll         + System.Text.Json, System.Net.Http.Json и их зависимости
dist/unity/com.gum.sdk-<версия>.zip     тот же пакет архивом
```

**Установка:** Window → Package Manager → **+** → **Add package from disk…** → `com.gum.sdk/package.json`.
Можно и просто скопировать папку `com.gum.sdk` в `Assets/Plugins/`.

**Без bash (Windows, PowerShell)** — то же самое вручную:

```powershell
dotnet publish sdk.csproj -c Release -f netstandard2.1 -o bin/unity-publish -p:Version=0.1.1
New-Item -ItemType Directory -Force dist/unity/com.gum.sdk/Runtime/Plugins
Copy-Item bin/unity-publish/*.dll, bin/unity-publish/GUM.SDK.xml, bin/unity-publish/GUM.SDK.pdb `
          dist/unity/com.gum.sdk/Runtime/Plugins/
```

Затем создать `package.json` и `Runtime/link.xml` с тем же содержимым, что пишет `build-unity.sh`.

**Платформы Unity:**

| Платформа | Бэкенд | Статус |
|---|---|---|
| Windows / macOS / Linux Standalone | Mono, IL2CPP | ✅ |
| Android | Mono, IL2CPP | ✅ — в Player Settings включить **Internet Access: Require** |
| iOS | IL2CPP | ✅ — для `http://` (без TLS) разрешить insecure HTTP в Player Settings |
| WebGL | — | ❌ нет `ClientWebSocket` / `HttpClient` |

Для IL2CPP обязателен `link.xml` из пакета: без него линковщик вырежет сеттеры моделей, которые
`System.Text.Json` вызывает через reflection, и ответы сервера будут приходить пустыми. Если включён
**Managed Stripping Level: High**, убедитесь, что `link.xml` лежит внутри проекта (в пакете он уже есть).

Создавайте `GUMClient` в главном потоке (например, в `Start`), сессию храните в
`Application.persistentDataPath`:

```csharp
gum = new GUMClient(new GUMOptions
{
    Url = "https://gum.example.com", ProjectKey = "gum_...",
    SessionFile = Path.Combine(Application.persistentDataPath, "gum-session.json"),
    Logger = Debug.LogWarning
});
```

### Godot 4 (.NET)

Godot 4 использует .NET 8, поэтому подключайте сборку `netstandard2.1` — проектом, NuGet-пакетом
(см. выше, NuGet выберет `netstandard2.1` сам) или DLL:

```xml
<!-- в .csproj проекта Godot -->
<ItemGroup>
  <ProjectReference Include="../sdk/sdk.csproj" />
</ItemGroup>
```

`GUMClient` создавайте в `_Ready()` — события SDK придут в главный поток Godot. Сессию храните в
`ProjectSettings.GlobalizePath("user://gum-session.json")`. Экспорт под Windows / Linux / macOS / Android —
стандартными пресетами Godot; Web-экспорт (как и WebGL) не поддерживается.

---

## Принципы

- **Не бросает исключений** из-за сети или ответа сервера: возвращает `null` / `false`, причина — в
  `gum.LastError` (`Code` — константы `GUMErrorCodes`). Исключение одно — отмена через `CancellationToken`.
- **События приходят в потоке, где создан клиент** (в Unity и Godot — в главном): обработчики могут сразу
  трогать UI.
- **Сессия хранится сама** — файл в LocalApplicationData (`GUMOptions.SessionFile`, `Profile`, `SaveSession`).
- **Состояние меняется только через GUM**: `SendEvent` / `Set` / `Add` возвращают `true`, когда GUM принял
  изменение и новое значение уже видно в модели; иначе в `LastError` — код нарушенного правила
  (`property_out_of_range`, `not_room_owner`…).

## Шпаргалка

### Игрок — `gum`

| | |
|---|---|
| `Login()` | восстановить прошлую сессию или войти гостем этого устройства |
| `Login(email, password)` / `Register(email, password)` | вход по email / привязать email к гостю |
| `UpdateProfile(name, avatarUrl)`, `Logout(everywhere)` | профиль, выход |
| `Player`, `IsLoggedIn`, событие `LoggedOut` | текущий игрок; сессия закончилась (выход, бан) |

### Комнаты — `gum`

| | |
|---|---|
| `JoinRoom("duel")` | быстрый вход по типу (для типа-очереди — подбор) |
| `JoinRoom(roomId, password)` | вход по Id (повторный — безопасен) |
| `CreateRoom(name, "duel", password)` / `CreateRoom(name, maxPlayers, password)` | новая комната по шаблону / без шаблона |
| `FindMatch("duel", onState, ct)` | подбор: очередь → готовность → комната группы |
| `GetRooms(type, search, includeFull)`, `GetMyRooms()`, `GetRoomTypes()` | списки |
| `Rooms`, `Connection`, `ConnectionChanged` | комнаты, где игрок сейчас; состояние соединения |

### Живая комната — `Room`, `RoomPlayer`

| | |
|---|---|
| `Players`, `Me`, `Owner`, `IsOwner`, `Status`, `IsActive` | обновляются сами |
| `room.Get<T>(key)`, `player.Get<T>(key)` | свойства комнаты / игрока |
| `room.SendEvent(key, value)` | число — изменить на него, иначе — задать; чьё свойство — решает шаблон |
| `room.Set(key, value)`, `room.Set(dict)`, `room.Add(key, delta)` | свойства комнаты |
| `player.Set(...)`, `player.Add(...)`, `player.SendEvent(...)` | свойства игрока (`room.Me` — свои) |
| `SendMessage(type, data, to)`, `Stream(type, data)` | сообщения игрокам (чат, позиция) — GUM их не проверяет |
| `Leave()`, `Kick(player)`, `Close()`, `Delete()` | управление |
| `Changed`, `PlayerJoined`, `PlayerLeft`, `PropertyChanged`, `MessageReceived`, `Left` | события |

### Ресурсы — `gum`

`GetBalance(code)`, `GetBalances()`, `GetResources()`, `GetHistory(code)`, `Spend(code, amount, reason, referenceId)`.
Получить ресурс игра может через свойство-ресурс шаблона (`room.SendEvent("gold", 25)` в пределах правил).

### Необязательно — `GUMServerClient`

Для игр со своим сервером (серверный ключ `gums_...`, никогда не в клиенте): `GetPlayerProfile`, `BanPlayer`,
`GetPlayerBalance`, `CreditPlayer`, `DebitPlayer`.

## Тесты

```sh
dotnet test ../tests/Sdk.Tests     # SDK на поддельном HTTP
dotnet test ../tests/Rooms.Tests   # SDK против настоящего Rooms Service (Docker или GUM_TEST_POSTGRES)
```
