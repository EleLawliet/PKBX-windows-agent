# PKBX Station Agent — Windows

El agente de estación para PCs, simuladores y estaciones de VR de las arenas pkbx
(plataforma `windows`). Mantiene el PC bloqueado hasta que recepción cobra una
sesión, lo abre durante esa sesión, lanza los juegos de la arena y vuelve a
bloquear por su cuenta a la hora de fin, haya red o no.

Hermano del quiosco de Android TV (`EleLawliet/PKBX`): mismo protocolo, mismas
reglas, misma prueba de aceptación (`device-sim conformance`).

- Diseño: [docs/superpowers/specs/2026-11-23-windows-agent-design.md](docs/superpowers/specs/2026-11-23-windows-agent-design.md)
- Plan: [docs/superpowers/plans/2026-11-23-windows-agent.md](docs/superpowers/plans/2026-11-23-windows-agent.md)
- Actualización al protocolo 2026-12-02: [docs/superpowers/plans/2026-12-03-protocol-2026-12-02.md](docs/superpowers/plans/2026-12-03-protocol-2026-12-02.md)

## Estado

Tareas 0–14 implementadas y con tests, y el agente al día con el protocolo
2026-12-02 (versión 0.2.0; `dotnet test`: 307 en verde). Falta lo que necesita un
PC real y PKBX:

- **Tarea 12, prueba en un PC:** instalar el servicio, ver el código de
  emparejamiento en el log y emparejar desde PKBX.
- **Tarea 15, aceptación:** cobrar/extender/terminar contra pkbx.land, bloqueo a
  `endsAt` sin red, hold de torneo, `game_launched`, matar el shell
  (`kiosk_removed`), avisos, `revoked` y `device-sim conformance` contra el agente.
- **Staging:** comprobar que una extensión se conserva cuando el servicio se
  reinicia antes del siguiente sync (`appliedCmdSeq`).

Pasos y checklist: [docs/prueba-en-pc.md](docs/prueba-en-pc.md).

Pendiente de confirmar con PKBX: qué URL codifica el QR de auto check-in. Hoy
es configurable (`Pkbx:CheckInUrl`, por defecto `{baseUrl}/checkin/{token}`)
porque `protocol.md` no lo dice.

## Proyectos

| Proyecto | Qué hace |
|---|---|
| `Pkbx.Protocol` | Port 1:1 de `core-protocol` (Kotlin): firmas Ed25519, keyset, verificación de estados, reloj del servidor, máquina de estados de la estación |
| `Pkbx.Agent.Core` | El agente: API HTTP de emparejamiento, cliente Socket.IO del gateway, el loop (`StationAgent`), avisos (`NoticeBoard`), almacén durable, catálogo de juegos, `UiState` para el shell |
| `Pkbx.Ipc` | Pipe servicio ⇄ shell: mensajes JSON por línea, cliente/servidor, vigilancia del latido |
| `Pkbx.Agent.Service` | Servicio de Windows (`PkbxAgent`, LocalSystem): secretos con DPAPI, logs, pipe con ACL |
| `Pkbx.Agent.Shell` | Shell WPF de la cuenta de quiosco: bloqueo por monitor, cuenta atrás y avisos del servidor, lanzador, Job Object |

## Compilar y probar

Requisitos: Windows 10/11 para el servicio y el shell (las bibliotecas compilan
en cualquier sistema), .NET 10 SDK, Node.js 22+ para `device-sim`.

```powershell
dotnet test
dotnet publish src/Pkbx.Agent.Service -c Release -r win-x64 --self-contained -o publish/service
dotnet publish src/Pkbx.Agent.Shell   -c Release -r win-x64 --self-contained -o publish/shell
```

## Cómo habla con pkbx

- **Emparejamiento por HTTP**, lo único que usa HTTP. Después, todo va por el
  socket del gateway: `hello`, `sync`, confirmaciones (`ack`) y reportes. Sin
  socket, el agente no envía nada y sigue bloqueando a la hora de fin por su
  cuenta; el siguiente `hello` lleva el estado del bloqueo y `appliedCmdSeq`, el
  último comando aplicado (nunca uno rechazado), que se guarda en disco.
- **Avisos, no botones.** La estación no ofrece extensiones: los jugadores
  extienden desde el móvil. El servidor manda `notices` (tiempo, saldo, próxima
  reserva, mensajes del personal) y el shell los muestra en la cuenta atrás y en
  la pantalla de bloqueo. Cada aviso se oculta a su hora, sin esperar otro estado.
- **`revoked`.** Si el socket se cierra con `revoked` o `repair_required`, el
  agente bloquea, muestra "llama al personal" y reconecta. Si el gateway rechaza
  esa conexión con el mismo código, borra la credencial y muestra un código de
  emparejamiento nuevo, sin reiniciar el servicio.

## Instalar en un PC de la arena

Como administrador:

```powershell
.\install\install.ps1 -Source .\publish\service -KioskAccount .\pkbx-kiosk -BaseUrl https://pkbx.land
```

- Copia a `%ProgramFiles%\PKBX\Agent`, crea `%ProgramData%\PKBX\agent` solo para
  SYSTEM y Administradores, registra `PkbxAgent` (inicio automático, reinicio
  ante fallo) y lo arranca.
- El código de emparejamiento aparece en la pantalla de bloqueo y en
  `%ProgramData%\PKBX\agent\logs\agent-AAAAMMDD.log`.
- `.\install\uninstall.ps1` lo quita y conserva el emparejamiento;
  `-Purge` borra también los datos (habrá que emparejar de nuevo).

Si la arena congela o restaura el disco (Deep Freeze, Reboot Restore, imágenes),
excluye `%ProgramData%\PKBX\agent`: guarda el contador `seq` y la sesión. Si se
restaura igual, el agente se recupera solo al primer `stale_seq` (salta el
contador hacia adelante), pero pierde los reportes que estaban en el buffer.

Para desarrollo, el shell acepta `--dev` y entonces habla con un servicio lanzado
desde una consola; sin esa opción solo acepta un pipe cuyo dueño sea SYSTEM.

El endurecimiento de Windows (cuenta de quiosco, Shell Launcher con
`Pkbx.Agent.Shell.exe` como shell, directivas) se hace con las herramientas de
Microsoft; no es código de este repo.

## Catálogo de juegos

`%ProgramData%\PKBX\agent\games.json`, una entrada por id de juego de PKBX. El
lanzador muestra solo los juegos que PKBX ofrece **y** están aquí. El servicio
lo relee al cambiar el archivo.

```json
{
  "games": {
    "<id de pkbx>": { "launch": "steam://rungameid/730", "closeOnLock": ["cs2.exe"] },
    "<otro id>":    { "launch": "C:\\Games\\AC\\acs.exe", "args": "", "workingDir": "C:\\Games\\AC" }
  }
}
```

`launch` es una ruta absoluta a un `.exe` (corre dentro de un Job Object y se
cierra al bloquear) o un URI de tienda; para estos, `closeOnLock` lista los
ejecutables que se cierran al bloquear, solo en la sesión del jugador. Una
entrada inválida se ignora y queda en el log.

## Contrato

El kit de dispositivos de pkbx (`protocol.md`, `simulator.md`,
`device-sim.mjs`) es interno. Pon tu copia en `docs/vendor/`; git lo ignora.
Donde el kit dice `pnpm device-sim <comando>`, ejecuta
`node device-sim.mjs <comando>` desde `docs/vendor/`.
