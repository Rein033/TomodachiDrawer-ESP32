#include <Arduino.h>
#include <Adafruit_TinyUSB.h>
#include <FastLED.h>
#include <SPIFFS.h>

// ── Board pins (Waveshare ESP32-S3-Zero) ─────────────────────────────────────
#define NEOPIXEL_PIN    21
#define BOOT_PIN        0       // Active-LOW; hold at startup = upload mode

// ── NeoPixel ─────────────────────────────────────────────────────────────────
#define NEOPIXEL_BRIGHT 127
#define RAINBOW_DIVISOR 4
static CRGB leds[1];

static void neopixel_set_rgb(uint8_t r, uint8_t g, uint8_t b) {
    leds[0] = CRGB(r, g, b);
    FastLED.show();
}

// ── TDLD storage ─────────────────────────────────────────────────────────────
#define TDLD_FILENAME   "/data.tdld"

// ── HID report descriptor (identical to RP2040 version — Hori Pokken layout) ─
static const uint8_t desc_hid_report[] = {
    0x05, 0x01, 0x09, 0x05, 0xA1, 0x01, 0x15, 0x00,
    0x25, 0x01, 0x35, 0x00, 0x45, 0x01, 0x75, 0x01,
    0x95, 0x10, 0x05, 0x09, 0x19, 0x01, 0x29, 0x10,
    0x81, 0x02, 0x05, 0x01, 0x25, 0x07, 0x46, 0x3b,
    0x01, 0x75, 0x04, 0x95, 0x01, 0x65, 0x14, 0x09,
    0x39, 0x81, 0x42, 0x65, 0x00, 0x95, 0x01, 0x81,
    0x01, 0x26, 0xff, 0x00, 0x46, 0xff, 0x00, 0x09,
    0x30, 0x09, 0x31, 0x09, 0x32, 0x09, 0x35, 0x75,
    0x08, 0x95, 0x04, 0x81, 0x02, 0xc0
};

// ── Gamepad state ─────────────────────────────────────────────────────────────
typedef uint16_t gamepad_button_t;

#define BTN_Y       ((gamepad_button_t)0x0001)
#define BTN_B       ((gamepad_button_t)0x0002)
#define BTN_A       ((gamepad_button_t)0x0004)
#define BTN_X       ((gamepad_button_t)0x0008)
#define BTN_L       ((gamepad_button_t)0x0010)
#define BTN_R       ((gamepad_button_t)0x0020)
#define BTN_ZL      ((gamepad_button_t)0x0040)
#define BTN_ZR      ((gamepad_button_t)0x0080)
#define BTN_MINUS   ((gamepad_button_t)0x0101)
#define BTN_PLUS    ((gamepad_button_t)0x0102)
#define BTN_LCLICK  ((gamepad_button_t)0x0104)
#define BTN_RCLICK  ((gamepad_button_t)0x0108)
#define BTN_HOME    ((gamepad_button_t)0x0110)
#define BTN_CAPTURE ((gamepad_button_t)0x0120)

#define DPAD_UP        0
#define DPAD_UPRIGHT   1
#define DPAD_RIGHT     2
#define DPAD_DOWNRIGHT 3
#define DPAD_DOWN      4
#define DPAD_DOWNLEFT  5
#define DPAD_LEFT      6
#define DPAD_UPLEFT    7
#define DPAD_NEUTRAL   8

#define STICK_LX     3
#define STICK_LY     4
#define STICK_RX     5
#define STICK_RY     6
#define STICK_CENTER 128

// Mapping C# Button enum (A=0,B=1,X=2,Y=3,...) -> report bits, same as RP2040
static const gamepad_button_t button_map[] = {
    BTN_A, BTN_B, BTN_X, BTN_Y, BTN_L, BTN_R,
    BTN_ZL, BTN_ZR, BTN_MINUS, BTN_PLUS, BTN_LCLICK,
    BTN_RCLICK, BTN_HOME, BTN_CAPTURE
};

// C# Stick enum: LX=0, LY=1, RX=2, RY=3
static const uint8_t stick_axis_map[] = {STICK_LX, STICK_LY, STICK_RX, STICK_RY};

// Report layout: [Btn1, Btn2, DPad, LX, LY, RX, RY, Padding]
static uint8_t current_report[8] = {0x00, 0x00, 0x08, 128, 128, 128, 128, 0x00};

// ── TDLD opcodes (must match FileControllerSink.cs, version 0x03) ─────────────
#define TDLD_VERSION         0x03
#define OPCODE_INVALID       0x0
#define OPCODE_PRESS_BUTTON  0x1
#define OPCODE_RELEASE_BUTTON 0x2
#define OPCODE_PRESS_DPAD    0x3
#define OPCODE_RELEASE_DPAD  0x4
#define OPCODE_RELEASE_ALL   0x5
#define OPCODE_DELAY         0x6
#define OPCODE_SET_STICK     0x7
#define OPCODE_TAP_BUTTON    0x8
#define OPCODE_TAP_DPAD      0x9
#define OPCODE_REPEAT_LAST_1 0xE
#define OPCODE_REPEAT_LAST_2 0xF

// bInterval matches the HID descriptor's polling interval
#define HID_BINTERVAL_MS 8

// ── USB device instances ──────────────────────────────────────────────────────
static Adafruit_USBD_HID  usbHid;
static Adafruit_USBD_CDC  usbCdc;

// ── HID helpers ───────────────────────────────────────────────────────────────
static inline void hid_press(gamepad_button_t btn) {
    current_report[btn >> 8] |= (uint8_t)(btn & 0xFF);
}
static inline void hid_release(gamepad_button_t btn) {
    current_report[btn >> 8] &= (uint8_t)~(btn & 0xFF);
}
static inline void hid_release_all(void) {
    current_report[0] = 0x00;
    current_report[1] = 0x00;
    current_report[2] = DPAD_NEUTRAL;
    current_report[3] = STICK_CENTER;
    current_report[4] = STICK_CENTER;
    current_report[5] = STICK_CENTER;
    current_report[6] = STICK_CENTER;
    current_report[7] = 0x00;
}
static inline void hid_set_dpad(uint8_t direction) { current_report[2] = direction; }
static inline void hid_set_stick(uint8_t axis, uint8_t value) { current_report[axis] = value; }

// ── Delay while keeping HID reports flowing ───────────────────────────────────
// On ESP32, the TinyUSB task runs in a separate FreeRTOS task so delay() keeps
// USB alive, but the Switch still expects a report every bInterval.
// This mirrors delay_ms_usb() from the RP2040 version.
static void delay_ms_hid(uint32_t ms) {
    uint32_t start = millis();
    uint32_t end   = start + ms;
    // Stop sending one interval early so the host can consume the last report
    uint32_t stopSending = (ms > HID_BINTERVAL_MS) ? (end - HID_BINTERVAL_MS) : end;

    while (millis() < end) {
        if (millis() < stopSending && usbHid.ready()) {
            usbHid.sendReport(0, current_report, sizeof(current_report));
        }
        delay(1);
    }
}

static void send_report(void) {
    while (!usbHid.ready()) delay(1);
    usbHid.sendReport(0, current_report, sizeof(current_report));
}

static void push_report(void) {
    send_report();
    if (current_report[0] != 0 || current_report[1] != 0) {
        neopixel_set_rgb(0, NEOPIXEL_BRIGHT, 0);   // green = button held
    } else {
        neopixel_set_rgb(10, 10, 10);               // dim white = idle
    }
}

// ── Error indicator ───────────────────────────────────────────────────────────
static void error_flash(int interval_ms) {
    while (true) {
        neopixel_set_rgb(NEOPIXEL_BRIGHT, 0, 0);
        delay(interval_ms);
        neopixel_set_rgb(0, 0, 0);
        delay(interval_ms);
    }
}

// ── Rainbow ───────────────────────────────────────────────────────────────────
static void get_rainbow(uint8_t hue, uint8_t *r, uint8_t *g, uint8_t *b) {
    if (hue < 85) {
        *r = 255 - hue * 3; *g = hue * 3;       *b = 0;
    } else if (hue < 170) {
        hue -= 85;
        *r = 0;             *g = 255 - hue * 3; *b = hue * 3;
    } else {
        hue -= 170;
        *r = hue * 3;       *g = 0;              *b = 255 - hue * 3;
    }
}

static void done_rainbow(void) {
    uint8_t hue = 0, r, g, b;
    while (true) {
        get_rainbow(hue, &r, &g, &b);
        neopixel_set_rgb(r / RAINBOW_DIVISOR, g / RAINBOW_DIVISOR, b / RAINBOW_DIVISOR);
        delay(10);
        hue++;
    }
}

// ── Single-byte opcode executor (shared between normal path and repeat) ───────
static void run_single_byte_opcode(uint8_t record) {
    uint8_t opcode = record >> 4;
    uint8_t nibble = record & 0xF;
    switch (opcode) {
        case OPCODE_PRESS_BUTTON:
            hid_press(button_map[nibble]);
            push_report();
            break;
        case OPCODE_RELEASE_BUTTON:
            hid_release(button_map[nibble]);
            push_report();
            break;
        case OPCODE_PRESS_DPAD:
            hid_set_dpad(nibble);
            push_report();
            break;
        case OPCODE_RELEASE_DPAD:
            hid_set_dpad(DPAD_NEUTRAL);
            push_report();
            break;
        case OPCODE_RELEASE_ALL:
            hid_release_all();
            push_report();
            break;
        case OPCODE_TAP_BUTTON:
            hid_press(button_map[nibble]);
            push_report();
            delay_ms_hid(25);
            hid_release(button_map[nibble]);
            push_report();
            delay_ms_hid(25);
            break;
        case OPCODE_TAP_DPAD:
            hid_set_dpad(nibble);
            push_report();
            delay_ms_hid(25);
            hid_set_dpad(DPAD_NEUTRAL);
            push_report();
            delay_ms_hid(25);
            break;
        default:
            error_flash(5000); // corruption?
            break;
    }
}

// ── Upload mode: receive TDLD over CDC serial and save to SPIFFS ──────────────
// Protocol (binary):
//   PC -> ESP32: [uint32 LE: file_size] [file_size bytes: tdld_data]
//   ESP32 -> PC: "OK\n"  on success, "ERR:<reason>\n" on failure
static void handleUpload(void) {
    neopixel_set_rgb(0, 0, NEOPIXEL_BRIGHT); // blue = waiting for host

    // Wait for CDC to be ready (host opens the port)
    unsigned long waitStart = millis();
    while (!usbCdc) {
        if (millis() - waitStart > 30000) {
            // Nobody connected after 30 s; go idle
            neopixel_set_rgb(NEOPIXEL_BRIGHT, 0, NEOPIXEL_BRIGHT);
            while (true) delay(1000);
        }
        delay(10);
    }

    neopixel_set_rgb(0, NEOPIXEL_BRIGHT / 2, NEOPIXEL_BRIGHT / 2); // cyan = connected

    // Read 4-byte file size
    uint32_t fileSize = 0;
    uint8_t* sizePtr = reinterpret_cast<uint8_t*>(&fileSize);
    for (int i = 0; i < 4; ) {
        if (usbCdc.available()) sizePtr[i++] = (uint8_t)usbCdc.read();
        delay(1);
    }

    if (fileSize == 0 || fileSize > 6u * 1024u * 1024u) {
        usbCdc.println("ERR:invalid size");
        error_flash(500);
        return;
    }

    uint8_t* buf = (uint8_t*)malloc(fileSize);
    if (!buf) {
        usbCdc.println("ERR:OOM");
        error_flash(500);
        return;
    }

    neopixel_set_rgb(NEOPIXEL_BRIGHT, NEOPIXEL_BRIGHT, 0); // yellow = receiving

    uint32_t received = 0;
    while (received < fileSize) {
        if (usbCdc.available()) buf[received++] = (uint8_t)usbCdc.read();
        else delay(1);
    }

    File f = SPIFFS.open(TDLD_FILENAME, FILE_WRITE);
    if (!f) {
        usbCdc.println("ERR:cannot open file");
        free(buf);
        error_flash(500);
        return;
    }
    f.write(buf, fileSize);
    f.close();
    free(buf);

    usbCdc.println("OK");
    neopixel_set_rgb(0, NEOPIXEL_BRIGHT, 0); // green = done
    while (true) delay(1000);
}

// ── Playback mode: run TDLD from SPIFFS as HID controller ────────────────────
static void handlePlayback(void) {
    neopixel_set_rgb(10, 10, 10); // dim white = waiting for switch

    // Wait for USB HID to be mounted by the Switch
    while (!TinyUSBDevice.mounted()) delay(1);

    // 3-flash countdown: sends neutral inputs so the Switch is ready
    for (int i = 0; i < 3; i++) {
        neopixel_set_rgb(NEOPIXEL_BRIGHT, NEOPIXEL_BRIGHT, 0);
        send_report();
        delay_ms_hid(500);
        neopixel_set_rgb(0, 0, 0);
        send_report();
        delay_ms_hid(500);
    }

    // Load TDLD from SPIFFS into RAM for speed (same strategy as RP2040 version)
    File f = SPIFFS.open(TDLD_FILENAME, FILE_READ);
    if (!f) {
        error_flash(250); // very fast = no TDLD file
        return;
    }

    size_t fileSize = f.size();
    uint8_t* data = (uint8_t*)malloc(fileSize);
    if (!data) {
        f.close();
        error_flash(500);
        return;
    }
    f.read(data, fileSize);
    f.close();

    const uint8_t* ptr = data;
    const uint8_t* dataEnd = data + fileSize;

    // Validate TDLD header ("TomoDachi Life Drawer")
    if (ptr[0] != 'T' || ptr[1] != 'D' || ptr[2] != 'L' || ptr[3] != 'D') {
        free(data);
        error_flash(250); // fast = bad magic
        return;
    }
    if (ptr[4] != TDLD_VERSION) {
        free(data);
        error_flash(1000); // slow = wrong version
        return;
    }
    ptr += 6; // 4-byte magic + 1-byte version + 1-byte padding

    uint8_t last_1byte_record = 0;
    bool working = true;
    while (working && ptr < dataEnd) {
        uint8_t record = *ptr++;
        uint8_t opcode = record >> 4;
        uint8_t nibble = record & 0x0F;

        switch (opcode) {
            case OPCODE_INVALID:
                working = false;
                break;
            case OPCODE_DELAY: {
                uint8_t b2 = *ptr++;
                uint16_t delayMs = ((uint16_t)nibble << 8) | b2;
                delay_ms_hid(delayMs);
                break;
            }
            case OPCODE_SET_STICK: {
                uint8_t val = *ptr++;
                hid_set_stick(stick_axis_map[nibble], val);
                push_report();
                break;
            }
            case OPCODE_REPEAT_LAST_1: {
                for (int i = 0; i < nibble; i++)
                    run_single_byte_opcode(last_1byte_record);
                break;
            }
            case OPCODE_REPEAT_LAST_2: {
                uint8_t b2 = *ptr++;
                uint16_t count = ((uint16_t)nibble << 8) | b2;
                for (uint16_t i = 0; i < count; i++)
                    run_single_byte_opcode(last_1byte_record);
                break;
            }
            default:
                run_single_byte_opcode(record);
                last_1byte_record = record;
                break;
        }
    }

    free(data);
    done_rainbow();
}

// ── TinyUSB HID callbacks (required by the library) ──────────────────────────
void tud_hid_set_report_cb(uint8_t instance, uint8_t report_id,
                           hid_report_type_t report_type,
                           uint8_t const* buffer, uint16_t bufsize) {
    (void)instance; (void)report_id; (void)report_type;
    (void)buffer;   (void)bufsize;
}

uint16_t tud_hid_get_report_cb(uint8_t instance, uint8_t report_id,
                               hid_report_type_t report_type,
                               uint8_t* buffer, uint16_t reqlen) {
    (void)instance; (void)report_id;
    if (report_type == HID_REPORT_TYPE_INPUT) {
        uint16_t size = (uint16_t)sizeof(current_report);
        if (size > reqlen) size = reqlen;
        memcpy(buffer, current_report, size);
        return size;
    }
    return 0;
}

// ── Arduino entrypoint ────────────────────────────────────────────────────────
void setup() {
    pinMode(BOOT_PIN, INPUT_PULLUP);
    delay(50); // debounce
    bool uploadMode = (digitalRead(BOOT_PIN) == LOW);

    FastLED.addLeds<WS2812, NEOPIXEL_PIN, GRB>(leds, 1);
    FastLED.setBrightness(NEOPIXEL_BRIGHT);
    neopixel_set_rgb(10, 10, 10);

    if (!SPIFFS.begin(true)) {
        error_flash(100); // very rapid = SPIFFS failure
    }

    if (uploadMode) {
        // ── Upload mode: CDC serial for receiving TDLD data ───────────────────
        // VID/PID left as Espressif default (0x303A:0x1001) so the OS loads
        // its built-in CDC-ACM driver without needing drivers installed.
        TinyUSBDevice.setManufacturerDescriptor("TomodachiDrawer");
        TinyUSBDevice.setProductDescriptor("TomodachiDrawer ESP32 Upload");
        TinyUSBDevice.setSerialDescriptor("TDLD-UPLOAD");

        usbCdc.begin(921600);
        handleUpload();
    } else {
        // ── Playback mode: HID controller (Hori Pokken) for Nintendo Switch ──
        TinyUSBDevice.setVID(0x0F0D);
        TinyUSBDevice.setPID(0x0092);
        TinyUSBDevice.setManufacturerDescriptor("HORI CO., LTD.");
        TinyUSBDevice.setProductDescriptor("POKKEN CONTROLLER");
        TinyUSBDevice.setSerialDescriptor("123456");

        usbHid.setBootProtocol(HID_ITF_PROTOCOL_NONE);
        usbHid.setPollInterval(HID_BINTERVAL_MS);
        usbHid.setReportDescriptor(desc_hid_report, sizeof(desc_hid_report));
        usbHid.setStringDescriptor("Tomodachi Gamepad");
        usbHid.begin();

        handlePlayback();
    }
}

void loop() {
    // All work is done inside setup() via handleUpload / handlePlayback.
    delay(1000);
}
