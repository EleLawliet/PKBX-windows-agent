# Prueba del agente en un PC

Checklist para las dos pruebas que faltan del plan: la Tarea 12 (probar en un PC)
y la Tarea 15 (aceptación). Marca cada casilla al comprobarla y anota lo que no
salga como se espera, con la hora, para buscarlo en el log.

Se prueba en dos etapas:

1. **Una máquina virtual sin quiosco**: comprueba que el agente empareja,
   bloquea y desbloquea.
2. **Un PC de la arena configurado como quiosco**: comprueba lo que solo se ve
   en el equipo real.

> No ejecutes el shell en tu PC de trabajo: cubre todos los monitores y no se
> puede cerrar desde la pantalla. Usa una VM (Hyper-V, por ejemplo).

## Antes de empezar

- [ ] Decidir el servidor: pkbx.land, o un PKBX local con los endpoints `dev`.
      Hace falta el local para los escenarios que usan `dev start`, `hold` o
      `signals`.
- [ ] Confirmar con PKBX qué URL codifica el QR de auto check-in. Hoy es
      `{baseUrl}/checkin/{token}` y se cambia con `--Pkbx:CheckInUrl=...`.
- [ ] Tener a mano un usuario de recepción que pueda emparejar estaciones y
      cobrar sesiones.
- [ ] Compilar en el PC de desarrollo y copiar las carpetas `publish\` al equipo
      de prueba:

```powershell
dotnet test
dotnet publish src/Pkbx.Agent.Service -c Release -r win-x64 --self-contained -o publish/service
dotnet publish src/Pkbx.Agent.Shell   -c Release -r win-x64 --self-contained -o publish/shell
```

## Etapa 1 — VM sin quiosco

### Arranque

- [ ] Arrancar el servicio en una consola, como tu usuario y sin instalarlo.
      Sin `KioskAccount`, el pipe solo acepta al usuario actual.

```powershell
mkdir C:\pkbx-test
.\publish\service\Pkbx.Agent.Service.exe `
  --Pkbx:BaseUrl=https://pkbx.land `
  --Pkbx:StatePath=C:\pkbx-test\state.json `
  --Pkbx:CatalogPath=C:\pkbx-test\games.json `
  --Pkbx:LogDirectory=C:\pkbx-test\logs
```

- [ ] En otra consola, arrancar el shell en modo desarrollo:
      `.\publish\shell\Pkbx.Agent.Shell.exe --dev`.
- [ ] El shell muestra la pantalla de bloqueo en todos los monitores.
- [ ] El código de emparejamiento aparece en pantalla y en
      `C:\pkbx-test\logs\agent-AAAAMMDD.log`.

### Emparejamiento

- [ ] Emparejar desde PKBX con ese código.
- [ ] La pantalla de bloqueo cambia a la marca de la arena, con el QR de
      check-in.
- [ ] En PKBX la estación aparece en línea.
- [ ] Al escanear el QR con el móvil se abre la página correcta.
- [ ] Reiniciar el servicio (Ctrl+C y volver a lanzarlo): sigue emparejado y
      no pide un código nuevo.

### Sesión

- [ ] Cobrar una sesión en recepción: el PC se desbloquea en 1–2 s.
- [ ] Extender la sesión desde el móvil del jugador (la estación no tiene
      botones de extensión): la cuenta atrás sigue la nueva hora de fin.
- [ ] Con menos de 5 minutos, aparece la cuenta atrás sin tapar el juego. Se
      muestra entera 6 s al aparecer y otra vez al llegar a 1:00; el resto del
      tiempo queda atenuada.
- [ ] Al llegar la hora de fin, el PC bloquea solo, en menos de 1 s.
- [ ] "Terminar sesión" desde el shell: bloquea y PKBX recibe la parada.
- [ ] Bloquear desde recepción a mitad de sesión: el PC bloquea al momento.
- [ ] Hold de torneo: el PC se desbloquea sin sesión, muestra la etiqueta del
      hold y bloquea a su hora de fin.

### Avisos

- [ ] A 5 minutos del fin aparece el aviso de tiempo, destacado, con
      "extiende desde tu teléfono" debajo si se puede extender.
- [ ] Enviar un mensaje del personal desde pkbx con la estación bloqueada: se ve
      en la pantalla de bloqueo, en todos los monitores.
- [ ] Enviar otro durante una sesión: aparece bajo la cuenta atrás aunque
      falten más de 5 minutos, y la superposición se ve entera 6 s.
- [ ] Cada mensaje desaparece solo a su hora de caducidad, sin que pase nada
      más.
- [ ] Un mensaje con aspecto de HTML o con un enlace (`<b>hola</b>
      https://…`) se ve tal cual, como texto, y no se puede pulsar.
- [ ] Al terminar la sesión desaparecen sus avisos; los del personal siguen
      hasta su hora.

### Desemparejar (`revoked`)

- [ ] Desemparejar la estación desde pkbx (o emparejarla a otro equipo): el PC
      bloquea y muestra "llama al personal".
- [ ] A los pocos segundos, sin reiniciar el servicio, aparece un código de
      emparejamiento nuevo, y en el log "revoked".
- [ ] Emparejar de nuevo con ese código: vuelve la pantalla de la arena.

### Sin red y con el reloj cambiado

- [ ] Cobrar una sesión, quitar la red de la VM y esperar el fin: bloquea igual.
- [ ] Mientras no hay red, el agente no envía nada (en el log no hay reintentos
      continuos, solo intentos de reconexión cada vez más espaciados, hasta
      10 s).
- [ ] Devolver la red: la estación vuelve a estar en línea y PKBX recibe el uso
      que quedó pendiente.
- [ ] Durante una sesión, adelantar y después atrasar la hora de Windows unos
      minutos: el bloqueo sigue a la hora real de fin, ni antes ni después.
- [ ] Cortar la red durante 1 minuto con el PC bloqueado y devolverla: reconecta
      sola en pocos segundos.

### Shell

- [ ] Matar `Pkbx.Agent.Shell.exe` desde el Administrador de tareas: a los
      ~10 s PKBX recibe `kiosk_removed`, una sola vez.
- [ ] Volver a lanzar el shell: recibe el estado actual al momento.

### Juegos

- [ ] Crear `C:\pkbx-test\games.json` con un juego que PKBX ofrezca en esta
      estación. Notepad sirve para la prueba:

```json
{
  "games": {
    "<id del juego en pkbx>": { "launch": "C:\\Windows\\System32\\notepad.exe" }
  }
}
```

- [ ] El lanzador muestra ese juego durante una sesión, sin reiniciar el
      servicio.
- [ ] Al lanzarlo, PKBX recibe `game_launched` para esa sesión.
- [ ] Al bloquear, primero se tapa la pantalla y luego se cierra el juego
      (como mucho en 5 s).
- [ ] Si hay un juego de tienda (Steam), probarlo con su `closeOnLock`: se cierra
      al bloquear.
- [ ] Una entrada inválida en `games.json` se ignora y queda anotada en el log.

## Etapa 2 — PC de la arena

### Instalación

- [ ] Crear la cuenta de quiosco: `net user pkbx-kiosk <clave> /add`.
- [ ] Instalar el servicio como administrador:

```powershell
.\install\install.ps1 -Source .\publish\service -KioskAccount .\pkbx-kiosk -BaseUrl https://pkbx.land
```

- [ ] El servicio `PkbxAgent` está en "Automático" y "En ejecución".
- [ ] `%ProgramData%\PKBX\agent` solo lo pueden abrir SYSTEM y los
      administradores.
- [ ] Copiar `publish\shell` a `C:\Program Files\PKBX\Shell`. `install.ps1` solo
      instala el servicio.
- [ ] Configurar Shell Launcher para que la cuenta `pkbx-kiosk` use
      `C:\Program Files\PKBX\Shell\Pkbx.Agent.Shell.exe` como shell, **sin**
      `--dev`. Requiere Windows Enterprise, Education o IoT Enterprise.
- [ ] Copiar `games.json` a `%ProgramData%\PKBX\agent\games.json`.

### Comprobaciones

- [ ] Iniciar sesión como `pkbx-kiosk`: aparece la pantalla de bloqueo, no el
      escritorio.
- [ ] Emparejar y repetir el ciclo de la etapa 1: sesión, extensión, fin, sin
      red, reloj, juegos y `kiosk_removed`.
- [ ] Reiniciar el PC: vuelve bloqueado y emparejado.
- [ ] Reiniciar el PC sin red: arranca bloqueado.
- [ ] Matar el proceso `Pkbx.Agent.Service.exe`: Windows lo reinicia en ~5 s.
- [ ] Varios monitores, si los hay, con distinta escala: la pantalla de bloqueo
      cubre todos.
- [ ] Suspender e hibernar durante una sesión y en bloqueo: al volver, el estado
      es el correcto.
- [ ] Comprobar si la tecla Windows, Alt+Tab, Ctrl+Alt+Supr o el Administrador
      de tareas dejan salir al jugador. Si es así, se corrige con directivas de
      Windows, no con código.
- [ ] Desinstalar con `.\install\uninstall.ps1` y reinstalar: conserva el
      emparejamiento. Con `-Purge`, pide emparejar de nuevo.

## Staging

Necesita un PKBX de staging (con las rutas `dev`) y la versión 0.2.0 del
agente. Comprueba que una extensión no se pierde si el agente se reinicia antes
de confirmarla con un `sync`.

- [ ] Cobrar una sesión y extenderla.
- [ ] Antes del siguiente `sync` (menos de 5 minutos), reiniciar el servicio
      (Ctrl+C y volver a lanzarlo) o cerrar y abrir la consola del Sandbox.
- [ ] En pkbx, la extensión se conserva: la hora de fin confirmada es la nueva.
- [ ] En el log, el `hello` tras el reinicio lleva `appliedCmdSeq` con el `seq`
      del comando de la extensión.

## Aceptación con los escenarios de `device-sim`

`device-sim conformance` no se conecta a este agente: ejecuta su propio
dispositivo simulado contra el servidor. Sirve para dos cosas:

- [ ] Ejecutarlo contra el PKBX local, para confirmar que el servidor de pruebas
      funciona. Desde `docs/vendor/`, con Node.js 22 o posterior:
      `node device-sim.mjs conformance --base-url http://localhost:3000 --state ./pc-01.json`.
      El archivo de estado tiene claves y credencial: no lo subas a git.
- [ ] Usar sus escenarios como checklist contra el agente real (ver
      `docs/vendor/simulator.md`). Varios ya están cubiertos arriba:

| Escenario | Qué comprobar con el agente | Hecho |
|---|---|---|
| `unlock-lock` | desbloquea en < 1 s tras cobrar; bloquea en < 1 s al llegar la hora de fin | [ ] |
| `hold` | hold sin sesión, con su etiqueta; bloquea a su hora de fin | [ ] |
| `clock-skew` | con el reloj de Windows 25 s adelantado y luego atrasado, bloquea a la hora real | [ ] |
| `stop` | "Terminar sesión" desde el shell llega y bloquea | [ ] |
| `extend` | una extensión hecha desde el móvil mueve la hora de fin y la cuenta atrás | [ ] |
| `extend-retired` | la estación no muestra botones de extensión | [ ] |
| `confirmed-time` | tras una extensión, el siguiente `sync` y el `hello` después de un corte llevan `appliedCmdSeq` (ver Staging) | [ ] |
| `notices` | aviso de tiempo con "extiende desde tu teléfono", saldo, próxima reserva y mensaje del personal; cada uno se oculta a su hora (ver Avisos) | [ ] |
| `game-launch` | `game_launched` aceptado en la sesión actual | [ ] |
| `reconnect` | tras un corte vuelve a conectar en < 5 s | [ ] |
| `replaced` | otra conexión con la misma credencial cierra la del agente, y el agente no reconecta | [ ] |
| `catch-up` | un cambio hecho con el agente desconectado se aplica al reconectar | [ ] |
| `revoked` | emparejar la estación a otro equipo: el agente bloquea, muestra "llama al personal", reconecta y, al confirmarlo el gateway, borra su credencial y pide un código nuevo | [ ] |
| `offline` | 40 s sin red: PKBX la marca fuera de línea; al volver, en línea | [ ] |

Los escenarios `replay`, `expired`, `unknown-key`, `wrong-station`, `stale-rev`,
`forge` y `rotation` necesitan mensajes falsificados. Los cubren los tests
automáticos (`dotnet test`), no esta prueba manual.

> `install.ps1` exige `https`. Contra un PKBX local en `http://localhost`,
> lanza el servicio en consola como en la etapa 1. Todavía no se ha probado si
> el agente acepta `http`.

## Si algo falla

- Log del servicio: `%ProgramData%\PKBX\agent\logs\agent-AAAAMMDD.log`. En la
  etapa 1 está en `C:\pkbx-test\logs`.
- Visor de eventos → Registros de Windows → Aplicación: avisos y errores de
  `PkbxAgent`.
- Anota la hora, qué hiciste y qué viste. Con eso y el log basta para
  investigarlo.
