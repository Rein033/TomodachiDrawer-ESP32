# TomodachiDrawer.Firmware (ESP32-S3)

Arduino + TinyUSB firmware for the **Waveshare ESP32-S3-Zero** (or any ESP32-S3
board with a WS2812B NeoPixel).  It replaces the original RP2040/Pico SDK
implementation while keeping the same TDLD binary protocol and Hori Pokken
Controller USB identity so the Nintendo Switch accepts it without drivers.

## Hardware

| Signal      | GPIO |
|-------------|------|
| WS2812B LED | 21   |
| BOOT button | 0    |
| USB D-/D+   | 19/20 (native, no adapter needed) |

## Two modes

**Normal boot** — USB HID (VID `0x0F0D` / PID `0x0092`, Hori Pokken):
- Reads the TDLD file from SPIFFS, emulates a Pro Controller, and executes the
  drawing sequence on the Nintendo Switch.

**Upload mode** (hold BOOT at startup) — USB CDC:
- Presents as a serial port.  The UI sends the TDLD data using a simple binary
  protocol (`uint32 LE size` header + raw bytes) and the firmware saves it to
  SPIFFS.  The LED turns green when done.

## LED colours

| Colour     | Meaning                      |
|------------|------------------------------|
| Dim white  | Waiting for Switch to mount  |
| Yellow ×3  | 3-flash countdown            |
| Green      | Button held / upload done    |
| Dim white  | No buttons held (idle)       |
| Blue       | Upload mode — waiting for PC |
| Cyan       | Upload mode — PC connected   |
| Yellow     | Upload mode — receiving data |
| Red blink  | Error (bad magic / OOM etc.) |
| Rainbow    | Drawing complete             |

## Building

```
# Install PlatformIO (https://platformio.org/)
cd TomodachiDrawer.Firmware
pio run            # build
pio run -t upload  # build + flash (ESP32 must be connected normally)
```

The first flash must be done via PlatformIO or `esptool.py`.  After that, image
data is uploaded from the UI without reflashing the firmware.

## Partition layout

A custom `partitions.csv` allocates 2 MB for the app and 6 MB for SPIFFS so
that TDLD files of up to 6 MB can be stored (typical files are 100–500 KB).
Requires an **8 MB flash** variant of the ESP32-S3 (e.g. Waveshare ESP32-S3-Zero).
