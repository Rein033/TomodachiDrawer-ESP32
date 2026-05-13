# TomodachiDrawer (ESP32-S3 Port)

TomodachiDrawer is a collection of firmware and software that generates inputs
to control a Nintendo Switch to draw arbitrary images in the Palette House.

> **This branch targets the ESP32-S3** (e.g. Waveshare ESP32-S3-Zero).
> The original RP2040 version lives on `master`.

## WARNING: Switch 1 is prone to desyncs
See #12.  The Switch 1 is prone to desyncing randomly from inexplicable lag
spikes (likely related to the 3-D preview).  Switch 2 users are unaffected.
0.3.1 and 0.3.2 added some mitigations but the lag case is still under
investigation.

<img src="Docs/baconator_preview.webp" width="600" alt="Tomodachi Drawer drawing a Baconator">
<img src="Docs/nurture_preview.webp" width="600" alt="Tomodachi Drawer drawing the Porter Robinson album art for Nurture">

The program splits images into layers matched to colours in the game and
generates optimised routes for the pen to follow.

## Hardware

**ESP32-S3-Zero** (Waveshare) — direct form-factor equivalent of the RP2040-Zero:
- Native USB OTG (no adapter) — can act as USB HID device directly
- Built-in WS2812B NeoPixel on GPIO 21
- BOOT button on GPIO 0

Any ESP32-S3 board with a WS2812B NeoPixel and native USB should work; just
adjust `NEOPIXEL_PIN` in `src/main.cpp`.

## How it works

The firmware has two modes, selected at boot:

| Boot condition | USB mode | Purpose |
|---|---|---|
| Normal (no button) | HID — Hori Pokken Controller | Plug into Switch and draw |
| Hold **BOOT** at startup | CDC serial | Receive TDLD data from the desktop UI |

### First-time firmware flash
```bash
cd TomodachiDrawer.Firmware
pio run -t upload      # or use esptool.py with the built .bin
```
After this the firmware is permanent; you don't reflash it for new images.

### For each image
1. Hold **BOOT** while plugging the ESP32 into your PC (or hold BOOT + press RESET).
2. Release BOOT once the LED turns **blue**.
3. Open the desktop UI, load your image, select your settings.
4. Click **"Export To ESP32!"** — the UI detects the serial port automatically
   and sends the TDLD data.
5. LED turns **green** when done. Unplug.
6. Plug the ESP32 into the Switch **without** holding BOOT.
7. The LED flashes **yellow × 3**, then drawing begins.  Rainbow = done!

### In-game prerequisites
- Navigate to the Palette House and open the **advanced** drawing UI.
- Top colour must be **Black**.
- Cursor at the **top-left** of your desired drawing area, fully zoomed out.
- **Pro Controller Wired Communication** enabled:
  System Settings → Controllers & Sensors → Pro Controller Wired Communication

## Desktop UI

The Avalonia cross-platform UI (Windows / macOS / Linux) provides:
- Image loading with colour-palette preview
- Colour-matcher selection (Euclidean, Redmean, CIE Lab, Arbitrary)
- TSP solver time-limit control
- Automatic ESP32 detection (upload mode)
- One-click TDLD transfer to ESP32
- Export to raw `.tdld` file for manual transfer

## LED colours

| Colour | Meaning |
|---|---|
| Dim white (idle) | Waiting for Switch to mount |
| Yellow × 3 | Pre-draw countdown |
| Green | Button held while drawing |
| Dim white | No buttons held |
| Blue | Upload mode — waiting for PC |
| Cyan | Upload mode — PC connected |
| Yellow (solid) | Upload mode — receiving data |
| Red blink (fast) | No TDLD file found |
| Red blink (slow) | Wrong TDLD version |
| Rainbow | Drawing complete |

## Project structure

```
TomodachiDrawer.Firmware/     ESP32-S3 Arduino firmware (PlatformIO)
  src/main.cpp                Main logic (HID + CDC modes)
  platformio.ini              Build configuration
  partitions.csv              2 MB app + 6 MB SPIFFS

TomodachiDrawer.Core/         .NET 10 C# library (platform-independent)
  CanvasDrawer.cs             Image → TDLD pipeline
  ColourPalette.cs            84-colour Tomodachi Life palette
  OutputSinks/                TDLD writer, timing sink, etc.

TomodachiDrawer.UI.Avalonia/  Cross-platform desktop UI
  ESP32Flasher.cs             ESP32 serial-port detection + TDLD upload
  MainWindow.axaml[.cs]       Main UI
```

## Contributing

The TDLD binary format is platform-agnostic — the Core library and UI are
unchanged from the RP2040 version.  Only the firmware and the flasher helper in
the UI are ESP32-specific.

Please refrain from leaning on AI for the routing/optimisation logic in Core;
prior experience showed AI-generated routing was slower than simple hand-written
algorithms.

## License
GPL-3.0 — derivatives must share their source.  See [LICENSE](./LICENSE).

## Dependencies

**Firmware**
- FastLED (WS2812B NeoPixel)
- Adafruit TinyUSB Library (USB HID + CDC)

**Desktop UI / Core**
- SkiaSharp (image reading/writing)
- Google.OrTools (TSP routing)
- SixLabors.ImageSharp (Wu quantizer)
- Avalonia (cross-platform UI)
- System.IO.Ports (ESP32 serial upload)
