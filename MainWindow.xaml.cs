using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace ScreenCast;

/// <summary>
/// Regras de threading:
///  • Todo o estado desta janela (_session, _active, _capturer, _devices…) só é tocado na thread da UI.
///  • DLNA: iniciar / parar / reiniciar passa sempre por _castLock — nunca há duas operações sobrepostas.
///  • Browser: a captura corre numa thread própria; as definições são trocadas por referência (atómico)
///    e a paragem (que espera pela thread) é feita fora da thread da UI.
///  • Eventos de threads de fundo (descoberta, falha do encoder) passam por Dispatcher.BeginInvoke.
/// </summary>
public partial class MainWindow : Window
{
    private static readonly (string Label, int Height)[] Resolutions =
    [
        ("Full HD · 1080p  (recomendado)", 1080),
        ("HD · 720p  (Wi-Fi fraco)", 720),
    ];

    // Nível de qualidade → bitrate (modo direto) e qualidade JPEG (modo browser)
    private static readonly (string Label, int Mbps, int Jpeg)[] Qualities =
    [
        ("Leve", 5, 50),
        ("Média", 8, 60),
        ("Alta", 12, 70),
        ("Muito alta", 16, 80),
        ("Máxima", 22, 90),
    ];

    private readonly AppSettings _settings = AppSettings.Load();
    private readonly ObservableCollection<DeviceItem> _devices = [];
    private readonly SemaphoreSlim _castLock = new(1, 1);
    private readonly DispatcherTimer _statsTimer;
    private readonly DispatcherTimer _restartTimer;
    private readonly DispatcherTimer _previewTimer;
    private readonly Storyboard _spin;
    private Forms.Screen[] _screens = Forms.Screen.AllScreens;

    // modo direto (DLNA)
    private CastSession? _session;
    private DeviceItem? _active;
    private CancellationTokenSource? _connectCts;
    private CancellationTokenSource? _searchCts;
    private bool _searching;
    private long _lastBytes;

    // modo browser
    private readonly FrameHub _hub = new();
    private readonly BrowserServer _browserServer;
    private ScreenCapturer? _capturer;
    private bool _browserBusy;
    private long _lastPreviewSeq = -1;
    private int _previewTick;

    private bool _loading = true;
    private bool _closing, _closeReady;

    public MainWindow()
    {
        InitializeComponent();
        DeviceList.ItemsSource = _devices;
        _spin = (Storyboard)FindResource("SpinStoryboard");
        _browserServer = new BrowserServer(_hub);

        LoadControls();
        _loading = false;
        UpdateUrls();

        _statsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _statsTimer.Tick += (_, _) => OnStatsTick();

        // Junta várias alterações seguidas (ex.: arrastar um slider) num só reinício da TV.
        _restartTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        _restartTimer.Tick += (_, _) =>
        {
            _restartTimer.Stop();
            if (_active != null && !_closing) _ = CastToAsync(_active);
        };

        _previewTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
        _previewTimer.Tick += (_, _) => OnPreviewTick();

        SourceInitialized += (_, _) => ApplyWindowEffects();
        StateChanged += (_, _) =>
        {
            Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
            MaxButton.Content = WindowState == WindowState.Maximized ? "" : "";
        };
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        Loaded += (_, _) => _ = SearchAsync();
    }

    // ================= definições =================

    private void LoadControls()
    {
        RefreshMonitors();
        foreach (var r in Resolutions) ResolutionCombo.Items.Add(r.Label);
        ResolutionCombo.SelectedIndex = Math.Clamp(_settings.TvResolutionIndex, 0, Resolutions.Length - 1);
        FpsSlider.Value = Math.Clamp(_settings.Fps, 15, 60);
        QualitySlider.Value = Math.Clamp(_settings.QualityLevel, 0, Qualities.Length - 1);
        AudioToggle.IsChecked = _settings.Audio;
        CursorToggle.IsChecked = _settings.ShowCursor;
        AwakeToggle.IsChecked = _settings.KeepAwake;
        UpdateSliderLabels();

        if (_settings.LastTab == 1) TabBrowser.IsChecked = true;
        else TabDevices.IsChecked = true;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() => { if (!_closing) RefreshMonitors(); });

    private void RefreshMonitors()
    {
        bool wasLoading = _loading;
        _loading = true;
        _screens = Forms.Screen.AllScreens;
        int selected = MonitorCombo.SelectedIndex >= 0 ? MonitorCombo.SelectedIndex : _settings.MonitorIndex;
        MonitorCombo.Items.Clear();
        for (int i = 0; i < _screens.Length; i++)
        {
            var s = _screens[i];
            MonitorCombo.Items.Add($"Ecrã {i + 1}  ·  {s.Bounds.Width}×{s.Bounds.Height}{(s.Primary ? "  ·  principal" : "")}");
        }
        MonitorCombo.SelectedIndex = Math.Clamp(selected, 0, _screens.Length - 1);
        _loading = wasLoading;
        if (!_loading && _capturer != null) _capturer.Settings = BuildCaptureSettings();
    }

    private System.Drawing.Rectangle SelectedBounds => _screens[Math.Clamp(MonitorCombo.SelectedIndex, 0, _screens.Length - 1)].Bounds;
    private int SelectedHeight => Resolutions[Math.Clamp(ResolutionCombo.SelectedIndex, 0, Resolutions.Length - 1)].Height;
    private (string Label, int Mbps, int Jpeg) SelectedQuality => Qualities[(int)QualitySlider.Value];

    private CastOptions BuildCastOptions() => new(
        SelectedBounds, SelectedHeight, (int)FpsSlider.Value, SelectedQuality.Mbps,
        AudioToggle.IsChecked == true, CursorToggle.IsChecked == true);

    private CaptureSettings BuildCaptureSettings() => new(
        SelectedBounds, SelectedHeight, (int)FpsSlider.Value, SelectedQuality.Jpeg, CursorToggle.IsChecked == true);

    private void SaveControls()
    {
        _settings.MonitorIndex = MonitorCombo.SelectedIndex;
        _settings.TvResolutionIndex = ResolutionCombo.SelectedIndex;
        _settings.Fps = (int)FpsSlider.Value;
        _settings.QualityLevel = (int)QualitySlider.Value;
        _settings.Audio = AudioToggle.IsChecked == true;
        _settings.ShowCursor = CursorToggle.IsChecked == true;
        _settings.KeepAwake = AwakeToggle.IsChecked == true;
        _settings.LastTab = TabBrowser.IsChecked == true ? 1 : 0;
    }

    private void Setting_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        SaveControls();
        if (ReferenceEquals(sender, AwakeToggle)) { ApplyKeepAwake(); return; }
        ApplySettingsToActive(audioChanged: ReferenceEquals(sender, AudioToggle));
    }

    private void Slider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (FpsValue == null || QualityValue == null) return; // ainda a construir a janela
        UpdateSliderLabels();
        if (_loading) return;
        SaveControls();
        ApplySettingsToActive(audioChanged: false);
    }

    private void ApplySettingsToActive(bool audioChanged)
    {
        // Browser: troca imediata (a thread de captura lê a nova referência no frame seguinte).
        if (_capturer != null && !audioChanged) _capturer.Settings = BuildCaptureSettings();

        // Direto: é preciso reiniciar o encoder → agrupa alterações seguidas.
        if (_active != null)
        {
            _restartTimer.Stop();
            _restartTimer.Start();
        }
    }

    private void UpdateSliderLabels()
    {
        FpsValue.Text = $"{(int)FpsSlider.Value} fps";
        QualityValue.Text = SelectedQuality.Label;
    }

    // ================= separadores =================

    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (DevicesPanel == null || BrowserPanel == null) return;
        bool browser = TabBrowser.IsChecked == true;
        DevicesPanel.Visibility = browser ? Visibility.Collapsed : Visibility.Visible;
        BrowserPanel.Visibility = browser ? Visibility.Visible : Visibility.Collapsed;
        SettingsHint.Text = browser
            ? "Aplica-se de imediato. Este modo não envia som — para som usa \"Direto para a TV\"."
            : "Aplica-se de imediato (a TV volta a ligar em poucos segundos).";
        if (!_loading) SaveControls();
    }

    private void UpdateLiveDots()
    {
        DevicesLiveDot.Visibility = _session != null ? Visibility.Visible : Visibility.Collapsed;
        BrowserLiveDot.Visibility = _capturer != null ? Visibility.Visible : Visibility.Collapsed;
    }

    // ================= modo direto: pesquisa =================

    private void Search_Click(object sender, RoutedEventArgs e) => _ = SearchAsync();

    private async Task SearchAsync()
    {
        if (_searching || _closing) return;
        _searching = true;
        _searchCts = new CancellationTokenSource();
        SearchButton.IsEnabled = false;
        SearchLabel.Text = "A pesquisar…";
        _spin.Begin(this, true);
        StartPulse();
        UpdateEmptyState();

        try
        {
            await DlnaDiscovery.SearchAsync(TimeSpan.FromSeconds(4), dev =>
                // Chamado numa thread de fundo → passa para a UI. O DeviceItem (BitmapImage) é criado na UI.
                Dispatcher.BeginInvoke(() =>
                {
                    if (_closing || _devices.Any(d => d.Device.Udn == dev.Udn)) return;
                    _devices.Add(new DeviceItem(dev));
                    UpdateEmptyState();
                }), _searchCts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowToast("Erro na pesquisa: " + ex.Message); }
        finally
        {
            _searching = false;
            _searchCts.Dispose();
            _searchCts = null;
            if (!_closing)
            {
                SearchButton.IsEnabled = true;
                SearchLabel.Text = "Pesquisar";
                _spin.Stop(this);
                StopPulse();
                UpdateEmptyState();
            }
        }
    }

    private void UpdateEmptyState()
    {
        EmptyState.Visibility = _devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DeviceCountText.Text = _searching ? "A procurar…"
            : _devices.Count switch { 0 => "Nenhum dispositivo", 1 => "1 dispositivo encontrado", var n => $"{n} dispositivos encontrados" };

        if (_searching)
        {
            EmptyTitle.Text = "A procurar dispositivos…";
            EmptyText.Text = "Confirma que a TV está ligada e na mesma rede que o PC.";
        }
        else
        {
            EmptyTitle.Text = "Nenhum dispositivo encontrado";
            EmptyText.Text = "Liga a TV, confirma que está na mesma rede Wi-Fi e carrega em Pesquisar. " +
                             "Em alternativa, usa o separador \"Browser da TV\".";
        }
    }

    private void StartPulse()
    {
        void Run(System.Windows.Shapes.Ellipse e, double delay)
        {
            var sb = new Storyboard { RepeatBehavior = RepeatBehavior.Forever, Duration = TimeSpan.FromSeconds(1.8 + delay) };
            var dur = TimeSpan.FromSeconds(1.8);
            var begin = TimeSpan.FromSeconds(delay);
            var sx = new DoubleAnimation(0.6, 1.6, dur) { BeginTime = begin };
            var sy = sx.Clone();
            var op = new DoubleAnimation(0.8, 0, dur) { BeginTime = begin };
            Storyboard.SetTarget(sx, e); Storyboard.SetTargetProperty(sx, new PropertyPath("RenderTransform.ScaleX"));
            Storyboard.SetTarget(sy, e); Storyboard.SetTargetProperty(sy, new PropertyPath("RenderTransform.ScaleY"));
            Storyboard.SetTarget(op, e); Storyboard.SetTargetProperty(op, new PropertyPath("Opacity"));
            sb.Children.Add(sx); sb.Children.Add(sy); sb.Children.Add(op);
            e.Tag = sb;
            sb.Begin(this, true);
        }
        Run(Pulse1, 0);
        Run(Pulse2, 0.9);
    }

    private void StopPulse()
    {
        foreach (var e in new[] { Pulse1, Pulse2 })
            if (e.Tag is Storyboard sb) { sb.Stop(this); e.Opacity = 0; }
    }

    // ================= modo direto: transmissão =================

    private void Device_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not DeviceItem item) return;
        if (item.State == DeviceState.Casting) { ShowToast($"Já estás a transmitir para {item.Name}."); return; }
        if (item.State == DeviceState.Connecting) return;
        _ = CastToAsync(item);
    }

    /// <summary>Liga (ou volta a ligar, com novas definições) a um dispositivo. Corre sempre na thread da UI.</summary>
    private async Task CastToAsync(DeviceItem item)
    {
        // Um pedido novo cancela uma ligação que ainda esteja a meio.
        _connectCts?.Cancel();
        var cts = new CancellationTokenSource();
        _connectCts = cts;

        await _castLock.WaitAsync(); // continua na thread da UI (sem ConfigureAwait(false))
        try
        {
            if (cts.IsCancellationRequested || _closing) return;

            bool sameDevice = ReferenceEquals(_active, item);
            await StopSessionCoreAsync(stopTv: !sameDevice);

            item.State = DeviceState.Connecting;
            var session = new CastSession(item.Device, BuildCastOptions());
            try
            {
                await session.StartAsync(cts.Token);
            }
            catch (Exception ex)
            {
                await session.StopAsync(stopTv: false);
                item.State = DeviceState.Idle;
                if (ex is not OperationCanceledException)
                    ShowToast($"Não foi possível transmitir para {item.Name}: {ex.Message}");
                return;
            }

            if (cts.IsCancellationRequested || _closing)
            {
                await session.StopAsync(stopTv: true);
                item.State = DeviceState.Idle;
                return;
            }

            _session = session;
            _active = item;
            item.State = DeviceState.Casting;
            session.Failed += msg => Dispatcher.BeginInvoke(() => OnSessionFailed(session, msg));
            _settings.LastDeviceUdn = item.Device.Udn;
            _lastBytes = 0;
            ApplyKeepAwake();
            UpdateCastBar();
            UpdateLiveDots();
            _statsTimer.Start();
        }
        finally
        {
            if (ReferenceEquals(_connectCts, cts)) _connectCts = null;
            cts.Dispose();
            _castLock.Release();
        }
    }

    /// <summary>Só chamar com _castLock adquirido.</summary>
    private async Task StopSessionCoreAsync(bool stopTv)
    {
        var s = _session;
        var item = _active;
        _session = null;
        _active = null;
        _statsTimer.Stop();
        if (s != null) await s.StopAsync(stopTv);
        if (item != null) item.State = DeviceState.Idle;
        ApplyKeepAwake();
        UpdateCastBar();
        UpdateLiveDots();
    }

    private async Task StopCastAsync(bool stopTv)
    {
        _restartTimer.Stop();
        _connectCts?.Cancel();
        await _castLock.WaitAsync();
        try { await StopSessionCoreAsync(stopTv); }
        finally { _castLock.Release(); }
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => _ = StopCastAsync(stopTv: true);

    /// <summary>
    /// Miracast: o Windows não deixa uma app iniciar o espelhamento, mas podemos abrir o painel "Transmitir" (Win+K)
    /// já com a lista de ecrãs sem fios — a TV Samsung aparece lá (Screen Mirroring). Atraso ~0,1–0,3 s.
    /// </summary>
    private async void Miracast_Click(object sender, RoutedEventArgs e)
    {
        // Os dois ao mesmo tempo não fazem sentido (e a TV mudaria de fonte): pára o modo DLNA primeiro.
        if (_session != null) await StopCastAsync(stopTv: true);
        try
        {
            Native.keybd_event(Native.VK_LWIN, 0, 0, UIntPtr.Zero);
            Native.keybd_event(Native.VK_K, 0, 0, UIntPtr.Zero);
            Native.keybd_event(Native.VK_K, 0, Native.KEYEVENTF_KEYUP, UIntPtr.Zero);
            Native.keybd_event(Native.VK_LWIN, 0, Native.KEYEVENTF_KEYUP, UIntPtr.Zero);
        }
        catch
        {
            try { Process.Start(new ProcessStartInfo("ms-settings-connectabledevices:devicediscovery") { UseShellExecute = true }); } catch { }
        }
        ShowToast("Escolhe a TV na lista do Windows. Para terminar, volta a abrir este painel (Win+K) e carrega em Desligar.");
    }

    private void OnSessionFailed(CastSession session, string message)
    {
        if (!ReferenceEquals(session, _session)) return; // já foi substituída
        ShowToast(message);
        _ = StopCastAsync(stopTv: true);
    }

    private void OnStatsTick()
    {
        var s = _session;
        if (s == null) return;

        // A TV deixou de ir buscar o stream (ex.: carregaram em "Voltar" no comando).
        if (DateTime.UtcNow - s.LastClientSeenUtc > TimeSpan.FromSeconds(20))
        {
            ShowToast($"{s.Device.Name} deixou de receber a transmissão.");
            _ = StopCastAsync(stopTv: false);
            return;
        }

        long bytes = s.BytesSent;
        double mbps = (bytes - _lastBytes) * 8 / 1_000_000.0;
        _lastBytes = bytes;
        var elapsed = DateTime.Now - s.StartedAt;
        string enc = s.EncoderName switch
        {
            "h264_nvenc" => "GPU NVIDIA",
            "h264_qsv" => "GPU Intel",
            "h264_amf" => "GPU AMD",
            _ => "CPU",
        };
        CastStats.Text = $"{Math.Min(SelectedHeight, SelectedBounds.Height)}p · {(int)FpsSlider.Value} fps · {mbps:0.0} Mbps · {enc}" +
                         $"{(AudioToggle.IsChecked == true ? " · com som" : "")} · {(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";
    }

    private void UpdateCastBar()
    {
        if (_active == null)
        {
            CastBar.Visibility = Visibility.Collapsed;
            return;
        }
        CastBar.Visibility = Visibility.Visible;
        CastTitle.Text = $"A transmitir para {_active.Name}";
        CastStats.Text = "A TV pode demorar alguns segundos a mostrar a imagem…";
    }

    // ================= modo browser =================

    private void BrowserStartStop_Click(object sender, RoutedEventArgs e)
    {
        if (_capturer != null) _ = StopBrowserAsync();
        else StartBrowser();
    }

    private void StartBrowser()
    {
        if (_browserBusy || _capturer != null) return;
        int port;
        try
        {
            port = _browserServer.Start(_settings.BrowserPort);
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message);
            return;
        }

        _capturer = new ScreenCapturer(_hub, BuildCaptureSettings());
        _capturer.Start();
        _lastPreviewSeq = -1;
        _previewTimer.Start();
        UpdateUrls();
        UpdateBrowserUi();
        ApplyKeepAwake();
        ShowToast(port != _settings.BrowserPort
            ? $"A porta {_settings.BrowserPort} estava ocupada — a usar {port}."
            : "Pronto! Abre o endereço no browser da TV.");
        _ = OpenOnTvAsync(port);
    }

    private CancellationTokenSource? _tvOpenCts;
    /// <summary>TV onde abrimos o browser (para o pôr em ecrã inteiro e o fechar no fim).</summary>
    private (DlnaDevice Tv, string Token)? _browserTv;

    /// <summary>
    /// Se houver uma TV Samsung na rede, manda-a abrir o browser no endereço do stream (API remota da Samsung).
    /// Sem Samsung, ou se falhar, fica como antes: o utilizador abre o endereço à mão.
    /// </summary>
    /// <summary>
    /// Ecrã inteiro no browser da TV: precisa de um "gesto" do utilizador, por isso carregamos no OK do comando
    /// (pela API remota) assim que a TV começa a receber imagens. A página trata o OK como pedido de ecrã inteiro.
    /// </summary>
    private async Task GoFullscreenOnTvAsync(DlnaDevice tv, string token, CancellationToken ct)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (_browserServer.ViewerCount == 0)
        {
            if (DateTime.UtcNow > until || _capturer == null) return;
            await Task.Delay(300, ct);
        }
        await Task.Delay(1500, ct); // a primeira imagem já está desenhada
        if (_capturer == null) return;
        await SamsungRemote.SendKeyAsync(tv.Address, token, "KEY_ENTER", ct);
    }

    private async Task OpenOnTvAsync(int port)
    {
        _tvOpenCts?.Cancel();
        var cts = _tvOpenCts = new CancellationTokenSource();
        var ct = cts.Token;
        try
        {
            List<DlnaDevice> Samsungs() => _devices.Select(d => d.Device)
                .Where(d => d.Manufacturer.Contains("Samsung", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(d => d.Udn == _settings.LastDeviceUdn)
                .ToList();

            var candidates = Samsungs();
            if (candidates.Count == 0 && !_searching)
            {
                await SearchAsync(); // ainda não se procurou (ou a TV estava desligada)
                if (ct.IsCancellationRequested) return;
                candidates = Samsungs();
            }

            foreach (var tv in candidates)
            {
                if (!await SamsungRemote.IsAvailableAsync(tv.Address, ct)) continue;
                if (ct.IsCancellationRequested || _capturer == null) return;

                var url = $"http://{NetUtil.LocalAddressFor(tv.Address)}:{port}";
                _settings.SamsungTokens.TryGetValue(tv.Udn, out var token);
                ShowToast($"A abrir o browser na {tv.Name}…");

                var r = await SamsungRemote.OpenBrowserAsync(tv.Address, url, token,
                    () => Dispatcher.BeginInvoke(() => ShowToast($"Na TV, aceita o pedido do ScreenCast (carrega em Permitir) — só da primeira vez.")),
                    ct);
                if (ct.IsCancellationRequested || _capturer == null) return;

                if (r.Ok)
                {
                    if (!string.IsNullOrEmpty(r.Token) && r.Token != token)
                    {
                        _settings.SamsungTokens[tv.Udn] = r.Token;
                        _settings.Save();
                    }
                    ShowToast($"Browser aberto na {tv.Name} — a imagem aparece em poucos segundos.");
                    if (!string.IsNullOrEmpty(r.Token))
                    {
                        _browserTv = (tv, r.Token);
                        await GoFullscreenOnTvAsync(tv, r.Token, ct);
                    }
                }
                else
                {
                    ShowToast(r.Message + " Abre o endereço à mão no browser da TV.");
                }
                return;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Write("abrir browser na TV: " + ex);
            if (!ct.IsCancellationRequested) ShowToast("Não foi possível abrir o browser na TV: " + ex.Message);
        }
    }

    private async Task StopBrowserAsync()
    {
        if (_browserBusy || _capturer == null) return;
        _tvOpenCts?.Cancel();
        _browserBusy = true;
        BrowserStartButton.IsEnabled = false;
        try
        {
            // Fecha o browser que abrimos na TV (tecla EXIT) — antes de desligar o stream, para não mostrar erro.
            if (_browserTv is var (tv, token))
            {
                _browserTv = null;
                try { await SamsungRemote.SendKeyAsync(tv.Address, token, "KEY_EXIT", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(4)); }
                catch { }
            }
            _previewTimer.Stop();
            _browserServer.Stop();
            var c = _capturer;
            await Task.Run(c.Stop); // Join da thread de captura — fora da thread da UI
            _capturer = null;
            _hub.Clear();
            PreviewImage.Source = null;
        }
        finally
        {
            _browserBusy = false;
            BrowserStartButton.IsEnabled = true;
            UpdateBrowserUi();
            ApplyKeepAwake();
        }
    }

    private void UpdateBrowserUi()
    {
        bool on = _capturer != null;
        BrowserStartLabel.Text = on ? "Parar" : "Iniciar";
        BrowserStartIcon.Text = on ? "" : "";
        BrowserStartButton.Background = (Brush)FindResource(on ? "DangerGradient" : "AccentBrush");
        PreviewPlaceholder.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        LiveBadge.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        StatsBadge.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (on) BrowserStatsText.Text = "A iniciar…";
        UpdateLiveDots();
    }

    private void OnPreviewTick()
    {
        var c = _capturer;
        if (c == null) return;

        // Pré-visualização (~5 fps, descodificada em tamanho reduzido) — só se o separador estiver visível.
        var seq = _hub.Sequence;
        var frame = _hub.Latest;
        if (frame != null && seq != _lastPreviewSeq && BrowserPanel.IsVisible && WindowState != WindowState.Minimized)
        {
            _lastPreviewSeq = seq;
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 960;
                bmp.StreamSource = new MemoryStream(frame);
                bmp.EndInit();
                bmp.Freeze();
                PreviewImage.Source = bmp;
            }
            catch { }
        }

        if (++_previewTick % 5 != 0) return;
        int viewers = _browserServer.ViewerCount;
        double mbps = c.AvgFrameBytes * c.ActualFps * 8 / 1_000_000.0;
        var size = c.OutputSize;
        string who = viewers switch { 0 => "à espera da TV", 1 => "1 a ver", _ => $"{viewers} a ver" };
        BrowserStatsText.Text = $"{who}  ·  {size.Width}×{size.Height}  ·  {c.ActualFps:0} fps  ·  {mbps:0.0} Mbps";
    }

    private void UpdateUrls()
    {
        var ips = NetUtil.GetLocalAddresses();
        int port = _browserServer.IsRunning ? _browserServer.Port : _settings.BrowserPort;
        string Url(string ip) => $"http://{ip}:{port}";
        UrlText.Text = ips.Count > 0 ? Url(ips[0]) : $"http://localhost:{port}";
        AltUrlsText.Text = ips.Count > 1
            ? "Se não funcionar, experimenta: " + string.Join("   ", ips.Skip(1).Take(3).Select(Url))
            : ips.Count == 0 ? "Sem rede detetada — liga o PC ao Wi-Fi ou cabo." : "A TV tem de estar na mesma rede que o PC.";
    }

    private void CopyUrl_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(UrlText.Text); ShowToast("Endereço copiado."); }
        catch { ShowToast("Não foi possível copiar."); }
    }

    private void OpenUrl_Click(object sender, RoutedEventArgs e)
    {
        if (_capturer == null) { ShowToast("Carrega em Iniciar primeiro."); return; }
        try { Process.Start(new ProcessStartInfo(UrlText.Text) { UseShellExecute = true }); } catch { }
    }

    // ================= comum =================

    private void ApplyKeepAwake()
    {
        bool active = _session != null || _capturer != null;
        Native.SetThreadExecutionState(active && AwakeToggle.IsChecked == true
            ? Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED | Native.ES_DISPLAY_REQUIRED
            : Native.ES_CONTINUOUS);
    }

    private void ShowToast(string message)
    {
        ToastText.Text = message;
        var anim = new DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(180))));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(4000))));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(4300))));
        Toast.BeginAnimation(OpacityProperty, anim);
    }

    private void ApplyWindowEffects()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        int dark = 1, round = 2;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>Fecho em dois tempos: pára as transmissões (e a TV) de forma limpa e só depois fecha.</summary>
    protected override async void OnClosing(CancelEventArgs e)
    {
        if (_closeReady) { base.OnClosing(e); return; }
        e.Cancel = true;
        if (_closing) return;
        _closing = true;

        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _searchCts?.Cancel();
        SaveControls();
        _settings.Save();
        Hide();
        try
        {
            await Task.WhenAll(StopCastAsync(stopTv: true), StopBrowserAsync()).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch { }

        _closeReady = true;
        Close();
    }
}
