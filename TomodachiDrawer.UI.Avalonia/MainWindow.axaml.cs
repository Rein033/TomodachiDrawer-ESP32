using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;

using SkiaSharp;

using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

using TomodachiDrawer.Core;
using TomodachiDrawer.Core.ImageProcessing;
using TomodachiDrawer.Core.ImageProcessing.Denoising;
using TomodachiDrawer.Core.ImageProcessing.Quantizers;
using TomodachiDrawer.Core.Models;
using TomodachiDrawer.Core.OutputSinks;

using Button = Avalonia.Controls.Button; // conflict with the Button enum in SinkEnums

namespace TomodachiDrawer.UI.Avalonia;

public partial class MainWindow : Window
{
    private const string SettingsFilePath = "settings.json";

    private string _currentImagePath = string.Empty;
    private readonly CancellationTokenSource _cts = new();


    private bool BusyExporting = false;
    private SwitchVersion _selectedSwitchVersion = SwitchVersion.None;
    private int _selectedThemeIndex = 0; // 0 is System.

    public MainWindow()
    {
        InitializeComponent();

        var quantizers = ColourPalette.Quantizers.Keys.ToList();
        quantizers.Insert(0, "Arbitrary");
        ColourMatcherComboBox.ItemsSource = quantizers;
        ColourMatcherComboBox.SelectedIndex = 0;

        var denoiserSelection = new List<string> { "None" };
        denoiserSelection.AddRange(ImageDenoiser.Denoisers.Keys);

        DenoisingComboBox.ItemsSource = denoiserSelection;
        DenoisingComboBox.SelectedIndex = 0;
        DenoisingComboBox.SelectionChanged += (_, _) => UpdatePreview();

        GetSettings();
        SwitchVersionComboBox.SelectedIndex = (int)_selectedSwitchVersion - 1;
        SetTheme(_selectedThemeIndex);
        AppThemeComboBox.SelectedIndex = _selectedThemeIndex;

        // this dont work
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);

#if DEBUG
        this.Title = $"TomodachiDrawer.UI.Avalonia - {GetVersionString(true)}";
#else
        this.Title = $"TomodachiDrawer.UI.Avalonia - {GetVersionString(false)}";
#endif

        StartESP32Polling();
        _ = PerformAsyncUpdateCheck();
    }

    private static string GetVersionString(bool includeCommit)
    {
        var currentVersion = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "dev";
        if (currentVersion.StartsWith("1.0.0"))
        {
            if (includeCommit)
            {
                return "dev-" + currentVersion.Split('+').Last();
            }
            else
            {
                return "dev";
            }
        }
        if (!includeCommit)
        {
            return currentVersion.Split('+').First();
        }
        return currentVersion;
    }

    private async Task PerformAsyncUpdateCheck()
    {
        try
        {
            var ourVersion = GetVersionString(false);
            if (ourVersion == "dev")
            {
                AppendLog("Skipping update check for dev.");
                return;
            }
            using var http = new HttpClient();
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"TomodachiDrawer {ourVersion}");

            using var response = await http.GetAsync("https://api.github.com/repos/Lucas7yoshi/TomodachiDrawer/releases/latest");
            response.EnsureSuccessStatusCode();
            using var responseStream = await response.Content.ReadAsStreamAsync();

            using var responseJsonObject = JsonDocument.Parse(responseStream);

            // 0.0.0 format, no v, no -.
            var releaseVersionTag = responseJsonObject.RootElement.GetProperty("tag_name").GetString() ?? "0.0.0";

            // see if its newer. TODO: Actually check that, only really effects using the artifacts from the release build before
            // i've published the release though.
            if (releaseVersionTag != null)
            {
                if (releaseVersionTag != ourVersion)
                {
                    _ = ShowMessageAsync(
                        "Update available",
                        "A new update is available on GitHub." +
                        $"\nCurrent Version: {ourVersion}" +
                        $"\nLatest Version: {releaseVersionTag}" +
                        $"\n\nDownload at:\nhttps://github.com/Lucas7yoshi/TomodachiDrawer",
                        new Uri("https://github.com/Lucas7yoshi/TomodachiDrawer/releases"), "Open Releases"
                    );
                }
                else
                {
                    AppendLog($"Up to date! {ourVersion}");
                }
            }
        }
        catch (Exception ex)
        {
            AppendLog($"Failed to check for updates: {ex.Message}");
        }

    }


    protected override void OnClosed(System.EventArgs e)
    {
        _cts.Cancel();
        base.OnClosed(e);
    }

    // ── ESP32 polling ─────────────────────────────────────────────────────────

    private void StartESP32Polling()
    {
        _ = Task.Run(async () =>
        {
            bool lastState = false;
            while (!_cts.Token.IsCancellationRequested)
            {
                var port = ESP32Flasher.FindESP32Port();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    bool hasImage = !string.IsNullOrEmpty(_currentImagePath);

                    // ExportTDLD only needs an image — no ESP32 required
                    ExportTDLDButton.IsEnabled = hasImage && !BusyExporting;

                    if (port != null)
                    {
                        ESP32StatusLabel.Text = $"ESP32 found: {port}";
                        ESP32StatusLabel.Foreground = Brushes.Green;

                        ExportESP32Button.IsEnabled = hasImage && !BusyExporting;
                        if (!lastState)
                        {
                            AppendLog($"ESP32 (upload mode) connected @ {port}");
                            lastState = true;
                        }
                    }
                    else
                    {
                        ESP32StatusLabel.Text = "ESP32 not found (hold BOOT to enter upload mode)";
                        ESP32StatusLabel.Foreground = Brushes.Red;

                        ExportESP32Button.IsEnabled = false;
                        if (lastState)
                        {
                            AppendLog("ESP32 disconnected.");
                            lastState = false;
                        }
                    }
                });

                try
                {
                    await Task.Delay(1000, _cts.Token);
                }
                catch (System.OperationCanceledException)
                {
                    break;
                }
            }
        });
    }
    #region Image/Preview
    private void LoadImage(string path)
    {
        if (!File.Exists(path))
        {
            AppendLog($"File does not exist..? {path}");
            return;
        }

        var img = SKBitmap.Decode(path);
        if (img == null)
        {
            AppendLog($"Failed to decode image: {path}");
            return;
        }

        if (img.Width > 256 || img.Height > 256)
        {
            float scale = Math.Min(256f / img.Width, 256f / img.Height);
            int newWidth = (int)(img.Width * scale);
            int newHeight = (int)(img.Height * scale);

            var resized = img.Resize(
                new SKImageInfo(newWidth, newHeight),
                new SKSamplingOptions(SKCubicResampler.CatmullRom)
            );
            img.Dispose();
            img = resized;

            string tempPath = Path.Combine(
                Path.GetTempPath(),
                $"tomodachi_{Path.GetFileName(path)}"
            );
            using var data = SKImage.FromBitmap(img).Encode(SKEncodedImageFormat.Png, 100);
            using var stream = File.OpenWrite(tempPath);
            data.SaveTo(stream);

            path = tempPath;
            AppendLog($"Image resized to {newWidth}x{newHeight}, saved to temp: {tempPath}");
        }

        _currentImagePath = path;
        ImagePathBox.Text = path;
        ExportTDLDButton.IsEnabled = true;
        UpdatePreview();
        TSPTimeLimitUpDown.Value = (decimal)
            CanvasDrawer.GetRecommendedTSPSolveTime(img.Width, img.Height);
        AppendLog($"Loaded image: {Path.GetFileName(path)} ({img.Width}x{img.Height})");
        img.Dispose();
    }

    private void UpdatePreview()
    {
        if (!File.Exists(_currentImagePath))
        {
            AppendLog($"File does not exist, cannot update preview: {_currentImagePath}");
            return;
        }

        var pal = new ColourPalette(new DummySink());
        var denoiser = DenoisingComboBox.SelectedItem?.ToString();
        var quantizerSettings = GetQuantizerSettings();
        var preview = pal.PreviewColourMapping(
            SKBitmap.Decode(_currentImagePath),
            quantizerSettings,
            denoiser
        );
        PreviewImage.Source = ToAvaloniaBitmap(preview);
        AppendLog(
            $"Updated preview for {Path.GetFileName(_currentImagePath)} using {quantizerSettings.quantizerName}"
        );
    }

    private static Bitmap? ToAvaloniaBitmap(SKBitmap skBitmap)
    {
        using var image = SKImage.FromBitmap(skBitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = new MemoryStream(data.ToArray());
        return new Bitmap(stream);
    }
    #endregion

    private void AppendLog(string msg)
    {
        Dispatcher.UIThread.Post(() =>
        {
            LogBox.Text = (LogBox.Text ?? "") + msg + "\n";
            LogBox.CaretIndex = LogBox.Text?.Length ?? 0;
        });
    }

    // messagebox replacement
    private async Task ShowMessageAsync(string title, string message, Uri? link = null, string? linkButtonText = null)
    {
        var buttonRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
        };

        var okButton = new Button
        {
            Content = "OK",
            Margin = new Thickness(0, 10, 0, 0),
            MinWidth = 80,
        };

        var stack = new StackPanel()
        {
            Margin = new Thickness(16)
        };
        buttonRow.Children.Add(okButton);

        Button? linkButton = null;

        if (link != null)
        {
            linkButton = new Button
            {
                Content = linkButtonText ?? "Open Link",
                Margin = new Thickness(0, 10, 0, 0),
                MinWidth = 80,
            };
            buttonRow.Children.Add(linkButton);
        }

        stack.Children.Insert(0, new SelectableTextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 400,
        });
        stack.Children.Add(buttonRow);

        var dialog = new Window
        {
            Title = title,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Width = 440,
            SizeToContent = SizeToContent.Height,
            Content = stack
        };

        okButton.Click += (_, _) => dialog.Close();
        linkButton?.Click += (_, _) =>
        {
            // Link button is only non-null if link is non-null so ! to indicate its safe.
            Launcher.LaunchUriAsync(link!);
        };
        await dialog.ShowDialog(this);
    }

    private async void OpenImageButton_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(
            new FilePickerOpenOptions
            {
                Title = "Open Image",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("Images")
                    {
                        Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp", "*.gif", "*.webp"],
                    },
                    new FilePickerFileType("All Files") { Patterns = ["*.*"] },
                ],
            }
        );

        if (files.Count > 0)
            LoadImage(files[0].TryGetLocalPath() ?? "");
    }

    private void ColourMatcherComboBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_currentImagePath))
            UpdatePreview();
        ColourLimitUpDown.IsEnabled =
            ColourMatcherComboBox?.SelectedValue?.ToString() == "Arbitrary";
    }

    private void TSPHelpButton_Click(object? sender, RoutedEventArgs e)
    {
        const string message =
            "TSP Solver Time Limit refers to how much time is alloted to the TSP solver.\n"
            + "TSP refers to the Travelling Sales Person problem, which is finding the optimal route among a set of points.\n"
            + "This is used to find the optimal path for the pen tool to take while drawing to minimize drawing time.\n\n"
            + "For larger images, the TSP solver can take longer to find an optimal route, its also possible it will never even find an optimal route if there is too many points.\n"
            + "For 64x64, 0.5s is generally fine, anything largest you should consider giving it more time.\n\n"
            + "This time is how long it is alloted PER colour, so if an image has 30 different colours used, 0.5s will take 15 seconds.\n"
            + "The TSP solve is not used always, a simpler \"snaking\" algorithm is used if its quicker, or if TSP didnt find anything in time, which it sometimes is, mostly for large continuous areas of colour.";

        _ = ShowMessageAsync("TSP Solver Time Limit", message);
    }

    private QuantizerSettings GetQuantizerSettings()
    {
        string quantizerName = ColourMatcherComboBox.SelectedItem!.ToString()!;
        if (quantizerName == "Arbitrary")
        {
            var colourCount = (int)(ColourLimitUpDown.Value ?? 32);
            return new QuantizerSettings(quantizerName, colourCount, default);
        }
        return new QuantizerSettings(quantizerName, default, default);
    }

    private async void ExportESP32Button_Click(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_currentImagePath))
            return;

        if (_selectedSwitchVersion == SwitchVersion.None)
        {
            _ = ShowMessageAsync(
                "Select Switch Version",
                "For compatibility, you must select a switch version in the dropdown." +
                "\n\nSwitch 1 is more prone to desyncs, so this avoids certain things that are particularly prone to desyncing." +
                "\nPlease be aware that even with Switch 1 selected, desyncs are unfortunately expected due to inconsistent and unpredictable lag in the drawing UI."
            );
            return;
        }

        var portName = ESP32Flasher.FindESP32Port();
        if (portName == null)
        {
            _ = ShowMessageAsync("ESP32 not found",
                "No ESP32 in upload mode was detected.\n\n" +
                "Hold the BOOT button while plugging in (or while pressing RESET), " +
                "then release once the LED turns blue.");
            return;
        }

        var imagePath = _currentImagePath;
        var denoiser  = DenoisingComboBox.SelectedItem?.ToString();
        var tspLimit  = (float)(TSPTimeLimitUpDown.Value ?? 0.5m);

        BusyExporting = true;
        ExportESP32Button.IsEnabled = false;
        TimeSpan totalTime = TimeSpan.MaxValue;
        var settings = GetQuantizerSettings();

        await Task.Run(async () =>
        {
            string tempPath = Path.Combine(
                Path.GetTempPath(),
                $"esp32output{System.Random.Shared.Next(1000000, 9999999)}.tdld"
            );

            AppendLog($"Generating inputs ({Path.GetFileName(tempPath)})…");
            var timingSink = new TimingSink();
            var drawer = new CanvasDrawer(timingSink, _selectedSwitchVersion, AppendLog);
            drawer.ConnectAndConfirmController();
            AppendLog("Starting to generate inputs...");
            await drawer.DrawImage(SKBitmap.Decode(imagePath), settings, denoiser, tspLimit, false);
            AppendLog($"True complete overall time is: {timingSink.TotalTime.TotalSeconds}s");

            var fileSink = new FileControllerSink(tempPath);
            timingSink.ReplayTo(fileSink);
            fileSink.Dispose();

            var tdldBytes = File.ReadAllBytes(tempPath);
            bool ok = await ESP32Flasher.UploadTDLDAsync(portName, tdldBytes, AppendLog);

            if (ok)
                AppendLog("Upload complete! Unplug the ESP32 and plug it into the Switch without holding BOOT.");

            if (File.Exists(tempPath))
                File.Delete(tempPath);
            totalTime = timingSink.TotalTime;
        });

        BusyExporting = false;
        ExportESP32Button.IsEnabled = true;

        SetEstimate(totalTime);
    }

    private void SetEstimate(TimeSpan time)
    {
        var estimateStr = $"{time:h\\hm\\ms\\s}";
        DrawTimeLabel.Text = $"Draw Time Estimate: {estimateStr}";
    }

    private async void ExportTDLDButton_Click(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_currentImagePath))
            return;

        if (_selectedSwitchVersion == SwitchVersion.None)
        {
            _ = ShowMessageAsync(
                "Select Switch Version",
                "For compatibility, you must select a switch version in the dropdown." +
                "\n\nSwitch 1 is more prone to desyncs, so this avoids certain things that are particularly prone to desyncing." +
                "\nPlease be aware that even with Switch 1 selected, desyncs are unfortunately expected due to inconsistent and unpredictable lag in the drawing UI."
            );
            return;
        }

        var file = await StorageProvider.SaveFilePickerAsync(
            new FilePickerSaveOptions
            {
                Title = "Save .TDLD",
                DefaultExtension = "tdld",
                FileTypeChoices = [
                    new FilePickerFileType("TDLD Drawing Data") { Patterns = ["*.tdld"] },
                    new FilePickerFileType("All Files") { Patterns = ["*.*"] },
                ],
            }
        );

        var outputPath = file?.TryGetLocalPath();
        if (outputPath == null)
            return;

        var imagePath = _currentImagePath;
        var denoiser  = DenoisingComboBox.SelectedItem?.ToString();
        var tspLimit  = (float)(TSPTimeLimitUpDown.Value ?? 0.5m);

        ExportTDLDButton.IsEnabled = false;
        BusyExporting = true;
        TimeSpan totalTime = TimeSpan.MaxValue;
        var settings = GetQuantizerSettings();

        await Task.Run(async () =>
        {
            AppendLog($"Generating TDLD data…");
            var timingSink = new TimingSink();
            var drawer = new CanvasDrawer(timingSink, _selectedSwitchVersion, AppendLog);
            drawer.ConnectAndConfirmController();
            AppendLog("Starting to generate inputs...");
            await drawer.DrawImage(SKBitmap.Decode(imagePath), settings, denoiser, tspLimit, false);
            AppendLog($"True complete overall time is: {timingSink.TotalTime.TotalSeconds}s");

            var fileSink = new FileControllerSink(outputPath);
            timingSink.ReplayTo(fileSink);
            fileSink.Dispose();

            AppendLog($"Saved TDLD to {outputPath}");
            totalTime = timingSink.TotalTime;
        });

        ExportTDLDButton.IsEnabled = true;
        BusyExporting = false;

        SetEstimate(totalTime);
    }

    private void OutputExplanationButton_Click(object? sender, RoutedEventArgs e)
    {
        _ = ShowMessageAsync(
            "ESP32-S3 Setup",
            "Your ESP32-S3-Zero (or similar) needs two things:\r\n"
                + "- The firmware (flashed once with esptool or PlatformIO)\r\n"
                + "- The drawing instructions (.TDLD), uploaded for each image\r\n\r\n"
                + "── Flashing the firmware (one-time) ──\r\n"
                + "Build with PlatformIO and run:\r\n"
                + "  pio run -t upload\r\n"
                + "or use 'esptool.py' to flash the built .bin files.\r\n\r\n"
                + "── Uploading image data ──\r\n"
                + "1. Hold the BOOT button while plugging in the ESP32 (or hold BOOT and press RESET).\r\n"
                + "2. Release BOOT once the LED turns blue — the device is now in upload mode.\r\n"
                + "3. Load your image here, then click \"Export To ESP32!\".\r\n"
                + "4. The LED turns green when the upload is complete.\r\n"
                + "5. Unplug and plug into the Switch WITHOUT holding BOOT.\r\n\r\n"
                + "If no TDLD data exists yet, the LED will flash red fast after the 3-flash countdown.\r\n"
                + "That is expected — just follow the upload steps above.\r\n\r\n"
                + "YOU MUST HAVE \"Pro Controller Wired Communication\" ENABLED.\r\n"
                + "Go to System Settings → Controllers & Sensors → Pro Controller Wired Communication\r\n"
        );
    }

    private void InGameSetupButton_Click(object? sender, RoutedEventArgs e)
    {
        _ = ShowMessageAsync(
            "In Game Setup",
            "Setup in game is fairly straightforward.\r\n"
                + "- Navigate to the palette house\r\n"
                + "- Ensure you are on the \"advanced\" drawing UI\r\n"
                + "- Ensure your top colour is set to Black (it is by default)\r\n"
                + "- Set your cursor to the TOP LEFT of where you want the drawing to be.\r\n"
                + "- Ensure the full area of the canvas that will be drawn is on screen.\r\n\r\n"
                + "If the canvas is zoomed in, it will cause the cursor to desync as the canvas moves when the cursor gets on the edges. Zooming out fully avoids this.\r\n\r\n"
                + "If your image is 256x256 or larger, set it all the way in the top left. If your image is smaller, set your cursor to where you want the topleft most pixel of your drawing to be."
        );
    }

    // this doesnt seem to work >:|
    // atleast on windows.

    private static void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File))
            return;
        var first = e.DataTransfer.TryGetFiles()?.FirstOrDefault();
        if (first != null)
            LoadImage(first.TryGetLocalPath() ?? "");
    }

    private void ColourLimitUpDown_ValueChanged(
        object? sender,
        NumericUpDownValueChangedEventArgs e
    ) => UpdatePreview();

    private void AppThemeComboBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        // Why does avalonia call this before AppThemeComboBox exists?? lol
        if (AppThemeComboBox == null)
            return;

        SetTheme(AppThemeComboBox.SelectedIndex);
    }

    private void SetTheme(int index)
    {
        var desiredTheme = index switch
        {
            1 => ThemeVariant.Light,
            2 => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };

        if (Application.Current is { } app)
        {
            app.RequestedThemeVariant = desiredTheme;
            _selectedThemeIndex = index;
        }
    }

    private void ColourMatcherHelpButton_Click(object? sender, RoutedEventArgs e)
    {
        _ = ShowMessageAsync(
            "Colour Matchers",
            "You have 4 options for colour matchers."
                + "\nEuclidean, Redmean, and CieLab work using the Pro modes default palette."
                + "\n\nArbitrary on the other hands works using the full colour range, selecting colours in-game is slower but you can achieve much better results."
                + "\nYou can tweak the number of colours it has by changing the value to the right of this button."
                + "\nTry and pick the lowest number that looks good to your standards to minimize draw time."
                + "\nLess colours means quicker drawing, and more opportunities for the solver to find large continous blocks it can draw quickly."
                + "\nIf time is of the essence, you can also enable Denoising which can increase the number of large spots for the larger brushes."
        );
    }
    #region Settings
    private void SaveSettings()
    {
        var settings = new AppSettings
        {
            SelectedSwitchVersion = _selectedSwitchVersion,
            SelectedThemeIndex = _selectedThemeIndex,
        };

        var json = JsonSerializer.Serialize(settings);
        File.WriteAllText(SettingsFilePath, json);
    }

    private void GetSettings()
    {
        if (File.Exists(SettingsFilePath))
        {
            try
            {
                var json = File.ReadAllText(SettingsFilePath);
                var settings = JsonSerializer.Deserialize<AppSettings>(json);

                if (settings != null)
                {
                    _selectedSwitchVersion = settings.SelectedSwitchVersion;
                    _selectedThemeIndex = settings.SelectedThemeIndex;
                    return;
                }
            }
            catch (Exception)
            {
                AppendLog("Failed to load settings. Using defaults.");
            }
        }

        _selectedSwitchVersion = SwitchVersion.None;
        _selectedThemeIndex = 0;
    }

    private class AppSettings
    {
        public SwitchVersion SelectedSwitchVersion { get; init; }

        public int SelectedThemeIndex { get; init; }
    }

    private void SwitchVersionComboBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (SwitchVersionComboBox.SelectedIndex == 0)
            _selectedSwitchVersion = SwitchVersion.Switch1;
        else
            _selectedSwitchVersion = SwitchVersion.Switch2;
        SaveSettings();
    }
    #endregion
}
