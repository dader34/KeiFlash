<p align="center">
  <img src="assets/keiflash.svg" width="88" alt="KeiFlash logo">
</p>

<h1 align="center">KeiFlash</h1>

<p align="center">
  Flash, tune and log Honda and Acura Keihin ECMs in your browser.<br>
  Nothing to install. No dealer tools.
</p>

<p align="center">
  <a href="https://keiflash.danner.ink"><b>Open KeiFlash</b></a>
</p>

![KeiFlash tune page](.github/screenshots/tune.png)

> [!WARNING]
> KeiFlash is still in development. Anything that writes to the car is at your own risk.

## What it does

| | |
|---|---|
| **Identify** | Part number, VIN and calibration, read-only |
| **Trouble codes** | Read the ECM's stored codes |
| **Live data** | Live values with recording, saved in the browser |
| **Read** | Back up the whole ECM or any range |
| **Flash** | Honda rewrite files or a bin, with checksums fixed and checks before writing |
| **Tune** | Pops and bangs, ignition-cut shifts and the speed limiter, adjustable live |

## Supported cars

| ECM | Car | Read | Flash |
|---|---|---|---|
| `37805-RK2-*` | Acura TL 3.7 (2009-2014) | Yes | Yes |
| `37805-RNA-*` | Honda Civic 1.8 (2006-2011) | Yes | Yes, with 5 V on DLC pin 12 |

## Getting started

1. Use desktop **Chrome** or **Edge**.
2. Plug a **CANable** (or any candleLight / gs_usb adapter) into the computer and the car's OBD port.
3. Turn the ignition on, engine off.
4. Open [keiflash.danner.ink](https://keiflash.danner.ink), press **Connect adapter**, then **Identify ECM**.

Read a backup of your ECM before you flash anything. Keep a battery charger on while flashing.

## Screenshots

**Flash, with every check shown before a byte is written**

![Flash page](.github/screenshots/flash.png)

**Live-data recordings, kept in the browser**

![Logs page](.github/screenshots/logs.png)

**Start screen**

![Start screen](.github/screenshots/splash.png)

## Development

```sh
cd web
python3 -m http.server 8000 --bind 127.0.0.1   # then open http://127.0.0.1:8000/keiflash/
for t in test/*.mjs; do node "$t"; done
```

Pushes to `main` deploy to Cloudflare. Honda program images are not in the repo;
the built-in tune is served from Cloudflare KV (see `web/wrangler.jsonc`).
