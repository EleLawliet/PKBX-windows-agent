# Agente de estación para Windows — plan de implementación

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Un agente `windows` que empareja, se mantiene en línea por el gateway, bloquea y desbloquea el PC según PKBX, lanza los juegos de la arena y pasa `device-sim conformance`.

**Architecture:** Servicio de Windows (decide; sin UI) + shell WPF en la sesión del jugador (muestra y lanza), unidos por un named pipe. Las reglas del protocolo son C# puro en `Pkbx.Protocol`, port 1:1 de `core-protocol` del repo de TV, con los mismos tests.

**Tech Stack:** .NET 10, C# 14, xUnit v3, `Microsoft.Extensions.TimeProvider.Testing` (FakeTimeProvider), `BouncyCastle.Cryptography` 2.x, `System.Text.Json` (source generators), `ClientWebSocket`, Worker Service (`Microsoft.Extensions.Hosting.WindowsServices`), WPF.

**Spec:** `docs/superpowers/specs/2026-11-23-windows-agent-design.md` · **Contrato:** `docs/vendor/protocol.md` · **Referencia de implementación:** repo `EleLawliet/PKBX` (`core-protocol`, `core-data`).

## Global Constraints

- `Pkbx.Protocol`, `Pkbx.Agent.Core` y `Pkbx.Ipc` apuntan a `net10.0` (corren y se testean en cualquier SO). Solo `Pkbx.Agent.Service` y `Pkbx.Agent.Shell` son `net10.0-windows`.
- `Nullable` habilitado, `TreatWarningsAsErrors` en todos los proyectos (`Directory.Build.props`).
- Nada en `Pkbx.Protocol` hace IO ni lee el reloj del sistema: el tiempo entra por `TimeProvider`.
- Un estado se **verifica antes de parsear**; se parsea el texto exacto de `payload`.
- El servicio nunca escribe la credencial ni la clave privada sin cifrar (DPAPI `LocalMachine`).
- Un solo mensaje en vuelo entre **ambos** transportes (socket y HTTP), en orden de `seq`.
- Sobre el juego no se muestra nada con más de 5:00 restantes (misma `OverlayPolicy` que la TV).
- El shell solo cierra procesos de su Job Object y los nombres de `closeOnLock` del catálogo.
- Cada tarea termina con `dotnet test` en verde y un commit.

## Vector de prueba cruzado (Kotlin / Node / C#)

Ed25519 es determinista: con esta semilla el agente .NET tiene que producir **exactamente** esta firma. Calculado con el crypto de Node (lo que usa el servidor).

```
seed (hex)  9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60   (RFC 8032, test 1)
publicKey   11qYAYKxCrfVS_7TyWQHOg7hcvPapiMlrwIaaPcHURo
type        hello
payload     {"deviceId":"dev_1","stationId":"st_1","seq":7,"sentAt":"2026-11-23T18:00:00.000Z","agentVersion":"0.1.0","platform":"windows","lockState":"locked"}
sig         itCixzo8ifPlHRBcrWDNzup9sA8VcVIh5ozvB9eKEqSo0G5nMMadPKN71AAGbMQ6tkSW4cDFSGUyeRnqhKiiAQ
credentialHash("abc") = ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad
```

## Review Focus

- **Orden de verificación** (§5.3) y que un estado rechazado no cambie el bloqueo. Tests en Task 5.
- **Timer de `endsAt` con el reloj ±25 s** y con el reloj de Windows cambiado a mitad de sesión. Tests en Task 6.
- **`seq` persistido antes de enviar**, también para reportes en buffer que salen después de un reinicio. Tests en Task 3 y 10.
- **`revoked` por socket sin confirmar** nunca borra la credencial. Test en Task 10.
- **Shell muerto**: el servicio sigue decidiendo y reporta `kiosk_removed` una vez. Test en Task 12.
- **Juego que no cierra**: el bloqueo cubre la pantalla de inmediato; el cierre del juego va aparte. Task 14.

---

## File Structure

```
PKBX-windows-agent/
  Directory.Build.props            net10.0, Nullable, TreatWarningsAsErrors, LangVersion latest
  Directory.Packages.props         versiones centralizadas
  PkbxAgent.slnx
  src/
    Pkbx.Protocol/                 Envelope.cs, Crypto.cs, Credential.cs, SeqCounter.cs, ServerClock.cs,
                                   KeysetTrust.cs, StateVerifier.cs, StationStateMachine.cs, ReconnectPolicy.cs, Model.cs
    Pkbx.Agent.Core/               Dto/*.cs (+ JsonContext), DeviceApi.cs, Gateway/SocketIoPacket.cs,
                                   Gateway/GatewayConnection.cs, AgentStore.cs, StationAgent.cs, Games/GameCatalog.cs
    Pkbx.Ipc/                      Messages.cs, PipeFraming.cs
    Pkbx.Agent.Service/            Program.cs, AgentWorker.cs, ShellPipeServer.cs, DpapiProtector.cs
    Pkbx.Agent.Shell/              App.xaml, LockWindow.xaml (una por monitor), OverlayWindow.xaml,
                                   LauncherView.xaml, PipeClient.cs, GameJob.cs, Rules/OverlayPolicy.cs, Rules/Palette.cs
  tests/
    Pkbx.Protocol.Tests/  Pkbx.Agent.Core.Tests/  Pkbx.Ipc.Tests/  Pkbx.Agent.Shell.Tests/ (solo Rules, net10.0)
  install/install.ps1  install/uninstall.ps1
  docs/vendor/                     (git ignorado) protocol.md, simulator.md, device-sim.mjs
```

---

### Task 0: Solución y build

**Files:** `Directory.Build.props`, `Directory.Packages.props`, `PkbxAgent.slnx`, los 5 proyectos y 4 de tests vacíos, `.gitignore` (incluye `docs/vendor/`).

- [x] Crear la solución con `dotnet new` (classlib ×3, worker, wpf, xunit ×4) y referencias según la tabla de proyectos del spec.
- [x] Centralizar versiones: `BouncyCastle.Cryptography`, `Microsoft.Extensions.Hosting.WindowsServices`, `Microsoft.Extensions.TimeProvider.Testing`, `xunit.v3`.
- [x] `dotnet build` y `dotnet test` en verde (0 tests).
- [x] Commit: `Scaffold the .NET 10 solution`.

### Task 1: Sobres y firma

**Files:** `Pkbx.Protocol/Envelope.cs`, `Crypto.cs`, `Credential.cs`; tests `CryptoTests.cs`.

- [x] `EnvelopeType` con los 10 tipos y su `Wire`; `SigningInput.Of(type, payload)` = UTF-8 de `pkbx-device-v1\n{wire}\n{payload}`.
- [x] `Base64Url` sin padding; `DeviceKey` (seed 32 bytes → `Ed25519PrivateKeyParameters`), `PublicKey` raw base64url (43), `Sign(bytes)`; `Ed25519Verifier.Verify(publicKey, msg, sig)` que nunca lanza (falso ante basura).
- [x] Guardar la clave como la semilla de 32 bytes (lo que DPAPI cifra en Task 7).
- [x] `DeviceCredential.Generate()` (32 bytes aleatorios), `HashHex` = SHA-256 hex del texto, `Header` = `Device {value}`.
- [x] Tests: **el vector cruzado de arriba** (firma exacta y verificación); firma de un tipo no verifica como otro; payload alterado falla; clave de 43 y firma de 86 caracteres; `credentialHash("abc")`.
- [x] Commit: `Sign envelopes with Ed25519 (BouncyCastle) matching the TV agent`.

### Task 2: Reloj y reconexión

**Files:** `ServerClock.cs`, `ReconnectPolicy.cs`; tests.

- [x] `ServerClock(TimeProvider)`: `OffsetMs`, `NowMs`, `DeviceNow`, `Learn(serverTime)` = `serverTime − deviceNow`.
- [x] `ReconnectPolicy(Random)`: 1.er intento 0–1000 ms; luego 1/2/4/8 s y 10 s, ×[0.8, 1.2]; `Reset()`.
- [x] Tests: port de `ReconnectPolicyTest.kt` (con `Random` sembrado) y offset aprendido con reloj ±25 s.
- [x] Commit.

### Task 3: `seq`

**Files:** `SeqCounter.cs` (+ `ISeqStore`); tests.

- [x] `Next()` guarda antes de devolver; `AtLeast(n)`; seguro entre hilos (`lock`).
- [x] Tests: no se repite tras "reinicio" (nuevo contador sobre el mismo store); `AtLeast` nunca baja.
- [x] Commit.

### Task 4: Keyset

**Files:** `KeysetTrust.cs`; tests.

- [x] `Candidate(newKeys, payload, sigs)` (firma tipo `keyset`; sin confianza previa debe ser autofirmado) sin cambiar nada; `Commit(keys, etag)`; `Clear()`.
- [x] Tests: port de `TrustAndValidationTest` (keyset): autofirmado, co-firmado, firma de otro tipo no cuenta, claves ausentes se descartan.
- [x] Commit.

### Task 5: Verificador de estados

**Files:** `StateVerifier.cs`, `Model.cs` (PollResult, Command, Screen, …, `VerifyFailure`, `RejectReason`); tests.

- [x] `Verify(envelope, type, trusted, parse, identity, deviceNowMs, offsetMs)` → `Rejected(failure)` | `Stale(rev)` | `Accepted(result, staleCommand, freshCommand)`, en el orden de §5.3; nonces por 120 s de reloj del dispositivo; gracia de 5 s.
- [x] `MarkApplied(result)`.
- [x] Tests: port completo de `TrustAndValidationTest` (orden de rechazos, gracia 5 s, ventana de nonce, `rev` viejo, comando viejo, `poll_result` usado como `state`).
- [x] Commit.

### Task 6: Máquina de estados

**Files:** `StationStateMachine.cs` (+ `ISessionStore`, `StationEvent`, `ApplyResult`, `LockReason`, `Usage`); tests con `FakeTimeProvider`.

- [x] Port de `StationStateMachine.kt`: `Boot`, `Apply`, `LockNow`, timer a `endsAt` con re-armado si dispara antes (>25 ms), avisos a 5 y 1 min, hold sin sesión, `EXPIRED`.
- [x] Tests: port de `StationStateMachineTest.kt` completo, más **cambiar la hora de Windows a mitad de sesión** (avanzar el reloj del dispositivo y re-aprender el offset) sin que el bloqueo se mueva.
- [x] Commit.

### Task 7: DTOs, HTTP y store

**Files:** `Agent.Core/Dto/*.cs` + `DeviceJsonContext`, `DeviceApi.cs`, `AgentStore.cs`, `IProtector` (DPAPI en Service; en tests, identidad).

- [x] DTOs exactos de `protocol.md` §2, §4, §7 (`PairStartRequest`, `PairStatusResponse`, `PairResultPayload`, `KeysetPayload`, `SyncPayload`, `PollPayload`, `PollResultDto`, `AckPayload`, `ReportPayload`, …). `platform = "windows"`.
- [x] `DeviceApi` con `HttpClient`: `Pair`, `PairStatus`, `Poll`, `Ack`, `Reports` → `ApiResult` (Ok | Auth(code) | StaleSeq | RateLimited(retryAfter) | Failed). Timeout 8 s.
- [x] `AgentStore`: JSON atómico (temp + `File.Replace`) en `%ProgramData%\PKBX\agent\state.json`; credencial y semilla pasan por `IProtector`; implementa `ISeqStore` e `ISessionStore`; reportes en buffer persistidos.
- [x] Tests: ida y vuelta de cada DTO contra JSON de ejemplo de `protocol.md`; `ApiResult` con un `HttpMessageHandler` falso (401 `revoked`, 409 `stale_seq`, 429 con `Retry-After`).
- [x] Commit.

### Task 8: Emparejamiento

**Files:** `StationAgent.cs` (parte de pairing); tests.

- [x] Generar clave y credencial si faltan (guardar antes de llamar), `Pair`, mostrar código, `PairStatus` cada `pollMs` con sobre `pair_status` (`kid = pairingId`), `expired` → código nuevo.
- [x] `paired`: keyset autofirmado → verificar `pair_result` → aprender reloj → guardar ids, `stationLabel`, `gatewayUrl`, claves; encolar `version { agentVersion, os }`.
- [x] Tests con `DeviceApi` falso: código → pending → paired; keyset no autofirmado no empareja; `pair_result` mal firmado no empareja.
- [x] Commit.

### Task 9: Cliente del gateway

**Files:** `Gateway/SocketIoPacket.cs`, `Gateway/GatewayConnection.cs`; tests.

- [x] Port de `SocketIoPacket.kt`: codificar/decodificar paquetes EIO 4 (`0` open, `2` ping, `3` pong, `4` message) y SIO 5 (`0` connect con `auth`, `2` event con ack id, `3` ack, `4` connect_error).
- [x] `GatewayConnection` sobre `ClientWebSocket`: URL `{gatewayUrl}/socket.io/?EIO=4&transport=websocket`, handshake con `{ auth: { credential } }`, responde pings, `EmitAsync(name, body, timeout 10 s)` con ack id, eventos `state` y `closing`, rechazo de handshake como excepción con el código; timeout propio de 10 s al conectar.
- [x] Tests: port de `SocketIoPacketTest.kt`; un servidor WebSocket en proceso (`Kestrel` en loopback) que hace handshake, ping, ack y `connect_error unauthorized`.
- [x] Commit.

### Task 10: El loop del agente

**Files:** `StationAgent.cs` (resto); tests con API y gateway falsos.

- [x] Socket: conectar al `gatewayUrl` verificado más reciente; `hello` primero; `ReconnectPolicy.Reset()` solo con `hello` aceptado; manejar `state` empujado igual que una respuesta.
- [x] `HandleState(response, type)`: keyset candidato → verificar → aplicar → ack de comando nuevo (`applied` / `rejected expired`) → `MarkApplied` → guardar → publicar UiState. Rechazo: ack `rejected` con `cmdSeq` = último aplicado.
- [x] `sync` 5 s antes de `qr.expiresAt` (con reintento 1/2/4… ≤ 30 s si vuelve el mismo token) y cada 5 min; `sync` inmediato tras un bloqueo no comandado.
- [x] Poll HTTP cada `nextPollMs` siempre; mientras el socket está arriba aplicar el poll solo si `rev` es nuevo.
- [x] Reportes: `usage` en buffer al bloquear una sesión real (`offline` si no había red), envío inmediato tras cada cambio; `stop`, `extension_request`, `tamper`, `game_launched` (una vez por juego y sesión).
- [x] Un mensaje en vuelo a la vez para ambos transportes (`SemaphoreSlim(1)`), sin cola mientras el socket está caído.
- [x] `closing replaced` → no reconectar, seguir con poll, avisar en log. `revoked`/`repair_required` por socket → bloquear y confirmar con poll; 401 HTTP igual → borrar y emparejar.
- [x] Tests: unlock < 1 s tras `state`; bloqueo en `endsAt` sin red; `replaced` no reconecta; `revoked` sin confirmar no borra; `seq` estrictamente creciente entre socket y HTTP.
- [x] Commit.

### Task 11: IPC

**Files:** `Pkbx.Ipc/Messages.cs`, `PipeFraming.cs`; `Service/ShellPipeServer.cs`; `Shell/PipeClient.cs`; tests.

- [x] Servicio → shell: `UiState` (modo, textos ya resueltos, marca, QR, `endsAt`, offset, juegos visibles, `extendOffer`, `seeStaff`, `online`).
- [x] Shell → servicio: `Heartbeat` (cada 2 s), `LaunchedGame { gameId }`, `ExtendRequest { minutes }`, `StopRequest`.
- [x] Pipe con ACL (SYSTEM + grupo del usuario de quiosco), JSON por línea, reconexión del cliente.
- [x] Tests de framing y de un par cliente-servidor en proceso.
- [x] Commit.

### Task 12: Servicio de Windows

**Files:** `Program.cs`, `AgentWorker.cs`, `DpapiProtector.cs`, `install/install.ps1`, `uninstall.ps1`.

- [x] Host con `AddWindowsService`, Event Log y archivo de log; arranca `StationAgent`; publica UiState al pipe.
- [x] Vigilar el latido del shell: > 10 s sin latido estando emparejado → `tamper kiosk_removed` (una vez por caída).
- [x] `install.ps1`: copiar a `%ProgramFiles%\PKBX\Agent`, crear `%ProgramData%\PKBX\agent` con ACL, `sc.exe create PkbxAgent start= auto`, recuperación ante fallo (reiniciar), parámetro `-BaseUrl https://pkbx.land`.
- [ ] Probar en un PC: instalar, ver el código en el log, emparejar desde PKBX.
- [x] Commit.

### Task 13: Shell — pantallas

**Files:** `App.xaml`, `LockWindow.xaml`, `OverlayWindow.xaml`, `Rules/OverlayPolicy.cs`, `Rules/Palette.cs`; tests de Rules.

- [x] Una `LockWindow` topmost sin bordes por monitor (`Screen.AllScreens`, re-armar en `DisplaySettingsChanged`); en el principal: marca, mensaje, QR (≥ 400 px de lado), código de emparejamiento o "llama al personal" según UiState.
- [x] Desbloqueado: ocultar las `LockWindow`; `OverlayWindow` click-through (`WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_NOACTIVATE`) solo con ≤ 5:00, a todo color 6 s y luego atenuada.
- [x] Port de `OverlayPolicy` y `Palette` del repo de TV con sus tests (contraste 4.5:1, colores de marca inválidos → paleta por defecto).
- [x] Commit.

### Task 14: Shell — lanzador y juegos

**Files:** `LauncherView.xaml`, `GameJob.cs`, `Agent.Core/Games/GameCatalog.cs`; tests del catálogo.

- [ ] `GameCatalog`: leer `games.json`; visibles = `games.items` ∩ catálogo; entradas inválidas se ignoran con log.
- [ ] Lanzar: ejecutable dentro de un Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) o URI con `UseShellExecute`; avisar `LaunchedGame` al servicio.
- [ ] Al pasar a bloqueado: cubrir pantallas **primero**; después `CloseMainWindow` a los procesos del Job, 5 s, terminar el Job; `closeOnLock` del catálogo solo en la sesión del jugador.
- [ ] Tests: intersección del catálogo, entradas inválidas, juego sin `launch`.
- [ ] Commit.

### Task 15: Aceptación

- [ ] Emparejar un PC contra pkbx.land; cobrar en recepción: desbloquea < 1 s; extender; terminar; bloqueo a `endsAt` con el cable de red desconectado; `usage` llega al volver la red.
- [ ] Hold de torneo: desbloquea sin sesión, sin `usage`.
- [ ] Lanzar un juego del catálogo: aparece `game_launched` en PKBX; al bloquear el juego se cierra.
- [ ] Matar el shell: Shell Launcher lo reabre; PKBX recibe `kiosk_removed`.
- [ ] `node docs/vendor/device-sim.mjs conformance …` contra el agente (ver `simulator.md`), incluido `game-launch`.
- [ ] Anotar resultados y pendientes en el README.
