# Agente de estación para Windows — diseño

Fecha: 2026-11-23 · Plataforma: `windows` · .NET 10 · Contrato: `docs/vendor/protocol.md`
(kit de dispositivos de PKBX, interno: cada uno pone su copia en `docs/vendor/`, que git ignora).

Hermano del kiosco de Android TV (repo `PKBX`): mismo protocolo, mismas reglas,
mismo criterio de aceptación. Lo aprendido allí está volcado aquí.

## Intención

En PCs, simuladores y estaciones VR de una arena, el agente hace lo mismo que la
TV frente a una consola: **la estación está bloqueada hasta que recepción cobra,
se abre para esa sesión, y se vuelve a bloquear sola al llegar `endsAt`**, aunque
se caiga la red. Además, a diferencia de la TV, **el PC lanza los juegos**: muestra
la lista de la arena (`games`) y, cuando el jugador abre uno, lo reporta
(`game_launched`) para que PKBX sepa qué se jugó.

## Objetivos

- Emparejar con un código (`ABCD-2345`) desde **Dispositivos → Vincular**, igual que la TV.
- Estar **en línea** para PKBX: socket del gateway arriba, `hello` aceptado. Sin
  socket la estación sale « Desconectada » y recepción no le puede cobrar.
- Desbloquear en < 1 s desde el comando y bloquear en < 1 s desde `endsAt`, con el
  reloj del PC ±25 s desfasado (criterio de conformidad).
- Pantalla de bloqueo con la marca de la arena, el QR de auto check-in y los
  mensajes del servidor, en **todos los monitores**.
- Durante la sesión, nada encima del juego salvo en los **últimos 5 minutos**
  (misma regla que la TV).
- Lanzador con los juegos de la arena; reporte `game_launched` una vez por juego y sesión.
- Al bloquear, cerrar **los juegos que el propio lanzador abrió**.
- Pasar `device-sim conformance` (incluido `game-launch`).

## No objetivos (por ahora)

- **Endurecer Windows** (que el jugador no pueda salir del escritorio de quiosco,
  abrir el administrador de tareas, etc.). Eso no es código del agente: lo
  configura quien administra los PCs con las herramientas de Microsoft
  (Shell Launcher / Assigned Access, cuenta de quiosco, directivas de grupo o
  Intune). El agente solo asume que su pantalla es el shell de esa cuenta y
  reporta `tamper` si desaparece.
- Actualización automática del agente (el modo `update_required` solo se muestra).
- Contenido VR dentro del visor: en VR el agente controla el PC al que va conectado.
- Instalador MSI. Para el piloto alcanza un script de instalación documentado.

## Anti-objetivos (fallaría aunque funcione)

- Que la decisión de bloquear viva en un proceso que el jugador pueda cerrar.
- Aplicar cualquier cosa de un estado que no verificó, o un `gatewayUrl` no firmado.
- Adivinar el juego por procesos en ejecución (el protocolo lo prohíbe: solo se
  reporta lo que el lanzador abrió).
- Cerrar procesos que el lanzador no abrió.
- Reconectar después de `closing replaced` o de un `revoked` confirmado.
- Guardar la credencial o la clave privada en texto plano.

## Arquitectura

```
          pkbx gateway (Socket.IO 4, WebSocket)      pkbx web (HTTP: pairing, poll 10 min, ack, reports)
                     ▲                                        ▲
                     │ hello / sync / ack / report            │
                     ▼ state push, closing                    │
 ┌──────────────── PC de la estación ─────────────────────────────────────────────┐
 │ Pkbx.Agent.Service  (servicio de Windows, sesión 0, sin UI) — DECIDE            │
 │   credencial + clave (DPAPI), seq, verificación, máquina de estados, timer de  │
 │   endsAt, reportes en buffer, socket + poll, reconexión                         │
 │                 ▲  named pipe local (ACL: SYSTEM + usuario de quiosco)          │
 │                 ▼  UiState  ⇄  LaunchGame / ExtendRequest / Stop / Heartbeat    │
 │ Pkbx.Agent.Shell  (WPF, sesión del jugador; shell de la cuenta de quiosco) — MUESTRA │
 │   pantalla de bloqueo por monitor, emparejamiento, ver al personal,             │
 │   aviso de últimos 5 min, lanzador de juegos (abre y cierra SUS procesos)       │
 └─────────────────────────────────────────────────────────────────────────────────┘
```

**Por qué dos procesos.** Un servicio de Windows corre en la sesión 0 y no puede
mostrar ventanas al jugador. La pantalla vive en la sesión del jugador, pero no
decide nada: si el jugador la mata, el servicio sigue bloqueado (no hay sesión
abierta en su estado), Shell Launcher la vuelve a abrir, y el servicio reporta
`tamper kiosk_removed` si el pipe queda más de 10 s sin latido mientras está
emparejado (bloqueado es el caso grave: el escritorio quedaría expuesto).

**Quién cierra los juegos.** El shell, porque los abrió en su sesión y guarda
sus procesos (Job Object). Cuando el servicio pasa a bloqueado, el shell cierra el
Job: primero cierre amable (CloseMainWindow, 5 s), luego terminación. El servicio
no toca procesos.

### Proyectos

| Proyecto | Tipo | Contenido | Depende de |
|---|---|---|---|
| `Pkbx.Protocol` | classlib | Reglas puras: sobres, Ed25519, credencial, seq, reloj, keyset, verificador, máquina de estados, política de reconexión. Sin IO. | BouncyCastle.Cryptography |
| `Pkbx.Agent.Core` | classlib | DTOs (System.Text.Json), cliente HTTP, cliente Engine.IO/Socket.IO, store, el loop `StationAgent` | Protocol |
| `Pkbx.Ipc` | classlib | Contratos del pipe (UiState y comandos del shell) y framing | — |
| `Pkbx.Agent.Service` | Worker Service | Host del servicio, pipe server, logs | Core, Ipc |
| `Pkbx.Agent.Shell` | WPF | Pantallas, overlay, lanzador, Job Object | Ipc |
| `tests/*` | xUnit | Un proyecto de tests por classlib | — |

`Pkbx.Protocol` es un port directo de `core-protocol` del repo de TV: mismos
nombres de clases, mismos casos de test. Si un test pasa en Kotlin y falla en C#,
el bug está en el port.

## Decisiones

| Tema | Decisión | Por qué |
|---|---|---|
| Runtime | .NET 10 (LTS), `net10.0-windows` para Service y Shell, `net10.0` para el resto | Es con lo que PKBX probó el socket; las classlibs corren en Linux/macOS para CI |
| Ed25519 | `BouncyCastle.Cryptography` (RFC 8032, API de bajo nivel `Ed25519`) | La BCL no trae Ed25519; el agente de TV llegó a lo mismo |
| Socket.IO | **Cliente propio** mínimo sobre `ClientWebSocket` (EIO 4 / SIO 5, solo WebSocket, sin reconexión de librería), port de `SocketIoPacket` + `Gateway` del repo de TV | `SocketIOClient` 3.1.2 deja `ConnectAsync` colgado tras un handshake rechazado (§10) y 4.x no está probado; el cliente propio ya funciona en la TV contra pkbx.land y el protocolo usa una parte chica de Socket.IO |
| Tiempo | `TimeProvider` (+ `FakeTimeProvider` en tests) | Timers de sesión de una hora corren en milisegundos en los tests |
| JSON | `System.Text.Json` con source generators; **verificar antes de parsear el texto exacto** | Nunca re-serializar antes de verificar |
| Secretos | Credencial y clave privada cifradas con **DPAPI `LocalMachine`** dentro de `%ProgramData%\PKBX\agent\state.json`; carpeta con ACL solo SYSTEM + Administradores | Fuera del alcance del usuario de quiosco |
| UI | WPF | Ventanas topmost a pantalla completa por monitor, una sola dependencia, madura en .NET 10 |
| IPC | Named pipe `\\.\pipe\pkbx-agent`, mensajes JSON por línea, ACL SYSTEM + usuario de quiosco | Local, sin red, con permisos de Windows |
| Logs | Event Log (`PKBX Agent`) + archivo rotativo en `%ProgramData%\PKBX\agent\logs` | Lo primero que mira soporte |
| Instalación piloto | `install.ps1` con `sc.exe create` (inicio automático, reinicio ante fallo) | MSI cuando haya flota |

## Juegos

El servidor manda `games: { etag, items: [{ id, name }], complete }`: nombres,
no cómo abrirlos. Cada PC tiene un **catálogo local** que el técnico de la arena
llena una vez:

```json
// %ProgramData%\PKBX\agent\games.json
{
  "games": {
    "<id de pkbx>": { "launch": "steam://rungameid/730" },
    "<otro id>":    { "launch": "C:\\Games\\AC\\acs.exe", "args": "", "workingDir": "C:\\Games\\AC" }
  }
}
```

- El lanzador muestra solo los juegos de `games.items` que tienen entrada en el catálogo.
- `launch` puede ser un ejecutable o un URI (`steam://`, `com.epicgames.launcher://`).
  Con un URI el lanzador abre el cliente de la tienda; ese proceso no queda en el
  Job, así que al bloquear se cierran los procesos del Job y, para tiendas, el
  catálogo puede declarar `"closeOnLock": ["cs2.exe"]` con los ejecutables a cerrar.
  Solo esos nombres, solo en la sesión del jugador.
- `game_launched { sessionId, gameId }` se envía al instante, una vez por juego y
  sesión, solo durante una sesión con `sessionId` (no en un hold).

## Reglas del protocolo (dónde viven)

Igual que en la TV; ver `protocol.md` §2–§8. Resumen para quien implemente:

1. Firma Ed25519 sobre `pkbx-device-v1\n<type>\n<payload>`; el tipo sale del transporte.
2. `credentialHash` = SHA-256 hex del **texto** de la credencial.
3. Un solo `seq` para todo (HTTP y socket), guardado **antes** de enviar.
4. Reloj: `offset = serverTime − deviceNow` de cada estado verificado; `sentAt` lleva el reloj propio.
5. Verificar en orden: kid → firma → `result.kid` → estación → expirado (+5 s) →
   nonce (120 s) → `rev` viejo (ignorar, sin ack) → comando viejo (aplicar el resto).
6. Volverse lo que dice el último estado; hold = desbloqueado sin sesión, sin `usage`.
7. Timer propio a `endsAt`; dispara pase lo que pase con la red.
8. Ack de cada comando nuevo una vez; unlock vencido → `rejected expired`.
9. Cambio de bloqueo no comandado → `sync` (o poll); `usage` en buffer al bloquear.
10. `sync` 5 s antes de `qr.expiresAt` y al menos cada 5 min.
11. Socket: `hello` primero (< 10 s); un mensaje en vuelo a la vez entre ambos
    transportes; nunca encolar mientras está caído.
12. Reconexión: 0–1000 ms, luego 1/2/4/8/10 s ×[0.8, 1.2]; reinicio solo con `hello` aceptado.
13. `closing replaced`: no reconectar, seguir con el poll y avisar.
14. `revoked` / `repair_required` por socket: bloquear y confirmar con un poll HTTP;
    401 HTTP con lo mismo = confirmado → borrar y re-emparejar.
15. Poll HTTP cada `nextPollMs` (10 min) aunque el socket esté arriba.

## Lecciones del agente de TV

- El cliente Socket.IO propio fue más simple que pelear con librerías; sus tests
  de framing (`SocketIoPacketTest`) se portan tal cual.
- "Un mensaje en vuelo" debe cubrir **ambos** transportes, o el servidor recibe
  `seq` desordenado y responde `stale_seq`.
- Logs con stack completo en el loop: los errores de pairing en hardware real
  solo se entendieron así.
- Probar contra pkbx.land desde el primer día de socket: el emulador no reproduce
  cortes de red; para Windows, desconectar el cable o deshabilitar el adaptador sí.

## Revisión: dónde mirar

- **Servicio sin shell** (shell caído, usuario no logueado): sigue emparejado,
  conectado y con su lógica de bloqueo intacta, y reporta `kiosk_removed` tras
  10 s sin latido (una vez por caída, no en bucle).
- **Reinicio del PC a mitad de sesión**: el servicio restaura la sesión si
  `endsAt` no pasó; el shell al volver pide el UiState y abre el lanzador.
- **Varios monitores / monitor conectado en caliente**: toda pantalla queda cubierta.
- **Juego que no cierra** con cierre amable: terminación a los 5 s, y el bloqueo
  no espera al juego para cubrir la pantalla.
- **Catálogo sin el juego** o `games` ausente: el lanzador no muestra ese juego;
  nunca un botón que no abre nada.
- **Reloj de Windows cambiado a mano** durante una sesión: el bloqueo sigue la
  hora del servidor (offset), no la del PC.
