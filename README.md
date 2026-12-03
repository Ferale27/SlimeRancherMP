# SlimeRancherMP (v0.2.0)

Mod cooperativo TCP **Host-authoritative** para **Slime Rancher** (Steam) usando **BepInEx 5.4** y **HarmonyX**.

El **Host** ejecuta la simulación real del mundo y comparte su partida en memoria al **Cliente** al conectarse (sin tocar las partidas guardadas locales del Cliente). El **Cliente** entra directamente en modo espejo/marioneta (`PuppetActor` + bloqueo de simulación local).

---

## Requisitos

- **Slime Rancher (Steam)** instalado en `C:\Program Files (x86)\Steam\steamapps\common\Slime Rancher` (configurable en `build.ps1` y `SlimeRancherMP.csproj`).
- **BepInEx 5.4.x** (probado con 5.4.23.6) y **HarmonyX** (`0Harmony.dll`).
- **.NET Framework 4.6+ / `csc.exe`** (`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`).

> Nota sobre el compilador: el proyecto usa `csc.exe` (C# 5.0). No utilices sintaxis de C# 6+ (`$""`, `?.`, `=>`, `nameof()`, `out var`, tuplas).

---

## Compilar e instalar

Desde PowerShell en la carpeta del proyecto (`C:\Users\Ferale\Documents\SlimeRancherMP`):

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

Esto compila `SlimeRancherMP.dll` y lo copia automáticamente a:
`C:\Program Files (x86)\Steam\steamapps\common\Slime Rancher\BepInEx\plugins\SlimeRancherMP.dll`

*(Asegúrate de cerrar todas las ventanas de `SlimeRancher.exe` antes de compilar para que el archivo DLL no esté bloqueado).*

---

## Uso en el juego

1. Abre **Slime Rancher** en dos ventanas (el mod activa `Application.runInBackground = true` para que ninguna ventana se pause al perder el foco) o en dos PCs por LAN / Radmin VPN / ZeroTier.
2. En el **Host**: carga tu partida (o entra al mundo) y pulsa **`F10`** -> **Crear Host** (puerto por defecto `27015`).
3. En el **Cliente**: desde el **Menú Principal** (sin necesidad de cargar partida previa), pulsa **`F10`**, introduce la IP del Host (`127.0.0.1` en local) y pulsa **Unirse (Cliente)**.
4. El Cliente recibirá automáticamente la partida del Host en memoria (`WorldSaveData`) y aparecerá en el rancho.

### Controles
- **`F10`**: Abrir/cerrar menú Multiplayer (conectar, opciones de sincronización, lista de jugadores, botón **TP** para teletransportarse y chat).
- **`Y`**: Abrir chat rápido.

---

## Qué está sincronizado

- **Jugadores y Avatar de Beatrix**: posición, rotación, inclinación de cámara, animación procedural (`Bip001`) al caminar/correr/saltar/aspirar, rayo de Vacpack y etiqueta de nombre.
- **Actores (Slimes, Plorts, Comida)**: simulación autoritativa en el Host (15 Hz dentro de 80 m), marionetas en Cliente con toma de propiedad (`PuppetActor`) al aspirar o sostener con el Vacpack y tombstones anti-duplicación.
- **Progreso y Mundo (Bloque A)**: llaves compartidas, puertas (`AccessDoor`), Gordos (`GordoEat` sin recompensas duplicadas en Cliente), cápsulas del tesoro (`TreasurePod`) y ranuras de puzle (`PuzzleSlot`).
- **Economía, Silos y Gadgets (Bloque B)**: ventas y precios diarios del Mercado de Plorts (`EconomyDirector`), contenido de Silos (`SiloStorage` / `SiloCatcher`) y colocación/retirada/rotación de Gadgets (`GadgetSite`).
- **Ciencia Slime, Mundo y Rancho (Bloque C)**: Refinería, planos e inventario de gadgets (`GadgetDirector`), interruptores (`WorldStateMasterSwitch`), Oasis (`Oasis`), velocidad de comederos (`SlimeFeeder`), bloqueo de comedero/colector en Cliente y avance de tiempo al dormir (`TimeDirector.FastForwardTo`).

---

## Documentación adicional

- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md): arquitectura técnica, protocolo binario (`PacketType` 1–38), flujo de red y listado de parches Harmony.
- [docs/ROADMAP.md](docs/ROADMAP.md): bloques completados y próximos pasos sugeridos.
