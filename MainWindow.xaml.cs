using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Input;
using System.Windows.Interop;

namespace IllBeats;

public partial class MainWindow : Window
{
    private const int WM_HOTKEY = 0x0312;
    private const int HOTKEY_UP = 1;
    private const int HOTKEY_DOWN = 2;
    private const int HOTKEY_NEXT = 3;
    private const int HOTKEY_PREVIOUS = 4;
    private const int HOTKEY_TOGGLE_PLAYBACK = 5;
    private static readonly TimeSpan VolumeCoalesceDelay = TimeSpan.FromMilliseconds(75);
    private static readonly TimeSpan ActiveDeviceCacheDuration = TimeSpan.FromSeconds(5);

    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_WIN = 0x0008;
    private const uint MOD_NOREPEAT = 0x4000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(
        IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private const string LegacyDataDirectoryName = "SpotifyHotkeys";
    private static readonly string AppDataDirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "IllBeats");

    private HwndSource? _source;
    private readonly SpotifyService _spotifyService = new(Path.Combine(
        AppDataDirectoryPath, "spotify-tokens.bin"));
    private readonly SemaphoreSlim _playerRequestLock = new(1, 1);
    private readonly Channel<PlayerCommand> _playerCommands =
        Channel.CreateUnbounded<PlayerCommand>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true
        });
    private readonly CancellationTokenSource _shutdown = new();
    private SpotifyDevice? _activeSpotifyDevice;
    private DateTimeOffset _activeDeviceCheckedAt;
    private int? _desiredSpotifyVolume;
    private bool? _isSpotifyPlaying;

    private KeyGesture? _up =
        new(Key.Up, ModifierKeys.Control | ModifierKeys.Alt);

    private KeyGesture? _down =
        new(Key.Down, ModifierKeys.Control | ModifierKeys.Alt);

    private KeyGesture? _next =
        new(Key.PageDown, ModifierKeys.Control | ModifierKeys.Alt);

    private KeyGesture? _previous =
        new(Key.PageUp, ModifierKeys.Control | ModifierKeys.Alt);

    private KeyGesture? _togglePlayback =
        new(Key.Space, ModifierKeys.Control | ModifierKeys.Alt);

    private enum CapturedHotkey { None, Up, Down, Next, Previous, TogglePlayback }
    private enum PlayerCommandType { VolumeDelta, Next, Previous, TogglePlayback }
    private readonly record struct PlayerCommand(
        PlayerCommandType Type, int Delta = 0, bool VolumeAlreadyApplied = false);

    private CapturedHotkey _capturing;
    private bool _registeredUp;
    private bool _registeredDown;
    private bool _registeredNext;
    private bool _registeredPrevious;
    private bool _registeredTogglePlayback;

    private int _step = 5;

    private readonly string _settingsPath = Path.Combine(
        AppDataDirectoryPath, "settings.json");

    private class Settings
    {
        public string? UpKey { get; set; } = "Up";
        public int UpModifiers { get; set; } = (int)(ModifierKeys.Control | ModifierKeys.Alt);

        public string? DownKey { get; set; } = "Down";
        public int DownModifiers { get; set; } = (int)(ModifierKeys.Control | ModifierKeys.Alt);

        public string? NextKey { get; set; } = "PageDown";
        public int NextModifiers { get; set; } = (int)(ModifierKeys.Control | ModifierKeys.Alt);

        public string? PreviousKey { get; set; } = "PageUp";
        public int PreviousModifiers { get; set; } = (int)(ModifierKeys.Control | ModifierKeys.Alt);

        public string? TogglePlaybackKey { get; set; } = "Space";
        public int TogglePlaybackModifiers { get; set; } =
            (int)(ModifierKeys.Control | ModifierKeys.Alt);

        public int Step { get; set; } = 5;
        public string SpotifyClientId { get; set; } = "";
    }

    public MainWindow()
    {
        InitializeComponent();

        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        LoadLogo();
        if (!MigrateLegacyData())
        {
            Close();
            return;
        }

        LoadSettings();

        var handle = new WindowInteropHelper(this).Handle;

        _source = HwndSource.FromHwnd(handle);
        _source?.AddHook(WndProc);
        _ = ProcessPlayerCommandsAsync(_shutdown.Token);

        if (!RegisterAll())
            HintText.Text = "Un raccourci est déjà utilisé par Windows ou une autre application.";

        if (_spotifyService.HasStoredTokens
            && !string.IsNullOrWhiteSpace(SpotifyClientIdTextBox.Text))
        {
            SpotifyStatus.Text = "Connexion à Spotify…";
            _ = RefreshSpotifyVolumeAsync();
        }
        else
        {
            SpotifyStatus.Text = "À connecter";
            VolumeText.Text = "—";
        }

        ConnectSpotifyButton.Content = _spotifyService.HasStoredTokens
            ? "Reconnecter" : "Connecter Spotify";
    }

    private bool MigrateLegacyData()
    {
        string legacyDirectoryPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            LegacyDataDirectoryName);

        try
        {
            foreach (string fileName in new[] { "settings.json", "spotify-tokens.bin" })
            {
                string sourcePath = Path.Combine(legacyDirectoryPath, fileName);
                string destinationPath = Path.Combine(AppDataDirectoryPath, fileName);

                if (File.Exists(destinationPath) || !File.Exists(sourcePath))
                    continue;

                Directory.CreateDirectory(AppDataDirectoryPath);
                File.Copy(sourcePath, destinationPath);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(
                this,
                "Impossible de transférer les préférences et la connexion Spotify vers le dossier IllBeats. " +
                "Les fichiers d’origine restent intacts.\n\n" + ex.Message,
                "IllBeats",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return false;
        }
    }

    private void LoadLogo()
    {
        var assetsPath = Path.Combine(AppContext.BaseDirectory, "Assets");
        var logoPath = Path.Combine(assetsPath, "logo.png");
        if (File.Exists(logoPath))
        {
            try
            {
                var logo = new BitmapImage();
                logo.BeginInit();
                logo.CacheOption = BitmapCacheOption.OnLoad;
                logo.UriSource = new Uri(logoPath, UriKind.Absolute);
                logo.EndInit();

                AppLogo.Source = logo;
                AppLogo.Visibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                HintText.Text = "Impossible de charger Assets\\logo.png : " + ex.Message;
            }
        }

        var iconPath = Path.Combine(assetsPath, "logo.ico");
        if (File.Exists(iconPath))
        {
            try
            {
                Icon = BitmapFrame.Create(
                    new Uri(iconPath, UriKind.Absolute),
                    BitmapCreateOptions.PreservePixelFormat,
                    BitmapCacheOption.OnLoad);
            }
            catch (Exception ex)
            {
                HintText.Text = "Impossible de charger Assets\\logo.ico : " + ex.Message;
            }
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;

        UnregisterAll(handle);

        _source?.RemoveHook(WndProc);
        _playerCommands.Writer.TryComplete();
        _shutdown.Cancel();
    }

    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(_settingsPath))
            {
                SpotifyClientIdTextBox.Text = "";
                UpdateButtonLabels();
                return;
            }

            var json = File.ReadAllText(_settingsPath);
            var settings = JsonSerializer.Deserialize<Settings>(json);

            if (settings == null)
                return;

            SpotifyClientIdTextBox.Text = settings.SpotifyClientId;

            _up = LoadGesture(settings.UpKey, settings.UpModifiers, _up);
            _down = LoadGesture(settings.DownKey, settings.DownModifiers, _down);
            _next = LoadGesture(settings.NextKey, settings.NextModifiers, _next);
            _previous = LoadGesture(
                settings.PreviousKey, settings.PreviousModifiers, _previous);
            _togglePlayback = LoadGesture(
                settings.TogglePlaybackKey,
                settings.TogglePlaybackModifiers,
                _togglePlayback);

            _step = settings.Step is 2 or 5 or 10 or 15
                ? settings.Step : 5;

            foreach (ComboBoxItem item in StepCombo.Items)
            {
                if (int.TryParse(item.Tag?.ToString(), out int value)
                    && value == _step)
                {
                    StepCombo.SelectedItem = item;
                    break;
                }
            }

            UpdateButtonLabels();
        }
        catch
        {
            HintText.Text = "Impossible de charger les préférences.";
        }
    }

    private static KeyGesture? LoadGesture(
        string? keyName, int modifiers, KeyGesture? fallback)
    {
        if (string.IsNullOrWhiteSpace(keyName))
            return null;

        return Enum.TryParse(keyName, out Key key)
            ? new KeyGesture(key, (ModifierKeys)modifiers)
            : fallback;
    }

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);

            var settings = new Settings
            {
                UpKey = _up?.Key.ToString() ?? "",
                UpModifiers = _up is null ? 0 : (int)_up.Modifiers,
                DownKey = _down?.Key.ToString() ?? "",
                DownModifiers = _down is null ? 0 : (int)_down.Modifiers,
                NextKey = _next?.Key.ToString() ?? "",
                NextModifiers = _next is null ? 0 : (int)_next.Modifiers,
                PreviousKey = _previous?.Key.ToString() ?? "",
                PreviousModifiers = _previous is null ? 0 : (int)_previous.Modifiers,
                TogglePlaybackKey = _togglePlayback?.Key.ToString() ?? "",
                TogglePlaybackModifiers = _togglePlayback is null
                    ? 0 : (int)_togglePlayback.Modifiers,
                Step = _step,
                SpotifyClientId = SpotifyClientIdTextBox.Text.Trim()
            };

            File.WriteAllText(
                _settingsPath,
                JsonSerializer.Serialize(settings,
                    new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            HintText.Text = "Impossible de sauvegarder les préférences.";
        }
    }

    private void IncreaseKeyButton_Click(object sender, RoutedEventArgs e)
    {
        StartCapturing(CapturedHotkey.Up, IncreaseKeyButton);
    }

    private void DecreaseKeyButton_Click(object sender, RoutedEventArgs e)
    {
        StartCapturing(CapturedHotkey.Down, DecreaseKeyButton);
    }

    private void NextKeyButton_Click(object sender, RoutedEventArgs e)
    {
        StartCapturing(CapturedHotkey.Next, NextKeyButton);
    }

    private void PreviousKeyButton_Click(object sender, RoutedEventArgs e)
    {
        StartCapturing(CapturedHotkey.Previous, PreviousKeyButton);
    }

    private void TogglePlaybackKeyButton_Click(object sender, RoutedEventArgs e)
    {
        StartCapturing(CapturedHotkey.TogglePlayback, TogglePlaybackKeyButton);
    }

    private void StartCapturing(CapturedHotkey hotkey, Button button)
    {
        _capturing = hotkey;
        button.Content = "En attente...";
        HintText.Text =
            "Appuie sur ta combinaison. Suppr / Retour arrière pour la retirer, Échap pour annuler.";

        Focus();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (_capturing == CapturedHotkey.None)
        {
            base.OnPreviewKeyDown(e);
            return;
        }

        if (e.Key == Key.Escape)
        {
            _capturing = CapturedHotkey.None;

            UpdateButtonLabels();

            HintText.Text = "Capture annulée.";
            e.Handled = true;
            return;
        }

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if ((key is Key.Delete or Key.Back)
            && Keyboard.Modifiers == ModifierKeys.None)
        {
            SetCapturedGesture(null);
            _capturing = CapturedHotkey.None;
            UpdateButtonLabels();
            HintText.Text = "Raccourci retiré. Clique sur Enregistrer les raccourcis.";
            e.Handled = true;
            return;
        }

        if (key is Key.LeftCtrl or Key.RightCtrl
            or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin)
        {
            e.Handled = true;
            return;
        }

        var modifiers = Keyboard.Modifiers;

        var gesture = new KeyGesture(key, modifiers);
        SetCapturedGesture(gesture);

        _capturing = CapturedHotkey.None;

        UpdateButtonLabels();

        HintText.Text = "Combinaison capturée. Clique sur Enregistrer les raccourcis.";

        e.Handled = true;
    }

    private void SetCapturedGesture(KeyGesture? gesture)
    {
        switch (_capturing)
        {
            case CapturedHotkey.Up: _up = gesture; break;
            case CapturedHotkey.Down: _down = gesture; break;
            case CapturedHotkey.Next: _next = gesture; break;
            case CapturedHotkey.Previous: _previous = gesture; break;
            case CapturedHotkey.TogglePlayback: _togglePlayback = gesture; break;
        }
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var gestures = new KeyGesture?[] { _up, _down, _next, _previous, _togglePlayback };
        var assignedGestures = gestures.OfType<KeyGesture>()
            .Select(gesture => (gesture.Key, gesture.Modifiers));
        if (assignedGestures.Distinct().Count() != assignedGestures.Count())
        {
            HintText.Text = "Les cinq raccourcis doivent être différents.";
            return;
        }

        var handle = new WindowInteropHelper(this).Handle;

        UnregisterAll(handle);

        if (!RegisterAll())
        {
            UnregisterAll(handle);

            HintText.Text = "Raccourci indisponible : combinaison déjà utilisée par Windows ou une autre application.";
            return;
        }

        SaveSettings();

        HintText.Text = "Raccourcis enregistrés et préférences sauvegardées !";
    }

    private bool RegisterAll()
    {
        var handle = new WindowInteropHelper(this).Handle;

        if (!RegisterOne(handle, HOTKEY_UP, _up, out _registeredUp)
            || !RegisterOne(handle, HOTKEY_DOWN, _down, out _registeredDown)
            || !RegisterOne(handle, HOTKEY_NEXT, _next, out _registeredNext)
            || !RegisterOne(handle, HOTKEY_PREVIOUS, _previous, out _registeredPrevious)
            || !RegisterOne(handle, HOTKEY_TOGGLE_PLAYBACK, _togglePlayback,
                out _registeredTogglePlayback))
        {
            UnregisterAll(handle);
            return false;
        }

        UpdateButtonLabels();

        return true;
    }

    private static bool RegisterOne(
        IntPtr handle, int id, KeyGesture? gesture, out bool registered)
    {
        if (gesture == null)
        {
            registered = false;
            return true;
        }

        uint modifiers = ToNativeModifiers(gesture.Modifiers) | MOD_NOREPEAT;
        registered = RegisterHotKey(
            handle, id, modifiers,
            (uint)KeyInterop.VirtualKeyFromKey(gesture.Key));

        return registered;
    }

    private void UnregisterAll(IntPtr handle)
    {
        if (_registeredUp)
            UnregisterHotKey(handle, HOTKEY_UP);
        if (_registeredDown)
            UnregisterHotKey(handle, HOTKEY_DOWN);
        if (_registeredNext)
            UnregisterHotKey(handle, HOTKEY_NEXT);
        if (_registeredPrevious)
            UnregisterHotKey(handle, HOTKEY_PREVIOUS);
        if (_registeredTogglePlayback)
            UnregisterHotKey(handle, HOTKEY_TOGGLE_PLAYBACK);

        _registeredUp = false;
        _registeredDown = false;
        _registeredNext = false;
        _registeredPrevious = false;
        _registeredTogglePlayback = false;
    }

    private static uint ToNativeModifiers(ModifierKeys modifiers)
    {
        uint result = 0;

        if (modifiers.HasFlag(ModifierKeys.Alt))
            result |= MOD_ALT;

        if (modifiers.HasFlag(ModifierKeys.Control))
            result |= MOD_CONTROL;

        if (modifiers.HasFlag(ModifierKeys.Shift))
            result |= MOD_SHIFT;

        if (modifiers.HasFlag(ModifierKeys.Windows))
            result |= MOD_WIN;

        return result;
    }

    private void UpdateButtonLabels()
    {
        IncreaseKeyButton.Content =
            GetGestureLabel(_up);

        DecreaseKeyButton.Content =
            GetGestureLabel(_down);
        NextKeyButton.Content =
            GetGestureLabel(_next);
        PreviousKeyButton.Content =
            GetGestureLabel(_previous);
        TogglePlaybackKeyButton.Content =
            GetGestureLabel(_togglePlayback);
    }

    private static string GetGestureLabel(KeyGesture? gesture)
    {
        return gesture?.GetDisplayStringForCulture(
            System.Globalization.CultureInfo.CurrentCulture) ?? "Aucun raccourci";
    }

    private IntPtr WndProc(
        IntPtr hwnd, int msg, IntPtr wParam,
        IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            switch (wParam.ToInt32())
            {
                case HOTKEY_UP:
                    QueueVolumeChange(_step);
                    break;
                case HOTKEY_DOWN:
                    QueueVolumeChange(-_step);
                    break;
                case HOTKEY_NEXT:
                    QueuePlayerCommand(new PlayerCommand(PlayerCommandType.Next));
                    break;
                case HOTKEY_PREVIOUS:
                    QueuePlayerCommand(new PlayerCommand(PlayerCommandType.Previous));
                    break;
                case HOTKEY_TOGGLE_PLAYBACK:
                    QueuePlayerCommand(new PlayerCommand(PlayerCommandType.TogglePlayback));
                    break;
            }

            handled = true;
        }

        return IntPtr.Zero;
    }

    private void QueueVolumeChange(int delta)
    {
        bool alreadyApplied = _desiredSpotifyVolume.HasValue;
        if (_desiredSpotifyVolume is int currentVolume)
        {
            _desiredSpotifyVolume = Math.Clamp(currentVolume + delta, 0, 100);
            ShowVolumeValue(_desiredSpotifyVolume.Value);
        }

        QueuePlayerCommand(new PlayerCommand(
            PlayerCommandType.VolumeDelta, delta, alreadyApplied));
    }

    private void QueuePlayerCommand(PlayerCommand command)
    {
        if (!_playerCommands.Writer.TryWrite(command))
            HintText.Text = "Impossible d’envoyer la commande Spotify.";
    }

    private async Task ProcessPlayerCommandsAsync(CancellationToken cancellationToken)
    {
        var deferredCommands = new Queue<PlayerCommand>();

        try
        {
            while (true)
            {
                PlayerCommand command;
                if (deferredCommands.Count > 0)
                {
                    command = deferredCommands.Dequeue();
                }
                else
                {
                    if (!await _playerCommands.Reader.WaitToReadAsync(cancellationToken))
                        return;

                    if (!_playerCommands.Reader.TryRead(out command))
                        continue;
                }

                if (command.Type == PlayerCommandType.VolumeDelta)
                {
                    await Task.Delay(VolumeCoalesceDelay, cancellationToken);

                    int unappliedDelta = command.VolumeAlreadyApplied
                        ? 0 : command.Delta;

                    while (_playerCommands.Reader.TryRead(out PlayerCommand next))
                    {
                        if (next.Type != PlayerCommandType.VolumeDelta)
                        {
                            deferredCommands.Enqueue(next);
                            break;
                        }

                        if (!next.VolumeAlreadyApplied)
                            unappliedDelta += next.Delta;
                    }

                    await ChangeSpotifyVolumeAsync(unappliedDelta, cancellationToken);
                }
                else
                {
                    await ExecutePlaybackCommandAsync(command.Type, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void StepCombo_SelectionChanged(
        object sender, SelectionChangedEventArgs e)
    {
        if (StepCombo.SelectedItem is ComboBoxItem item
            && int.TryParse(item.Tag?.ToString(), out int value))
        {
            _step = value;

            if (IsLoaded)
                SaveSettings();
        }
    }

    private async void ConnectSpotifyButton_Click(object sender, RoutedEventArgs e)
    {
        string clientId = SpotifyClientIdTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(clientId))
        {
            HintText.Text = "Saisis d’abord le Client ID de ton application Spotify Developer.";
            SpotifyClientIdTextBox.Focus();
            return;
        }

        ConnectSpotifyButton.IsEnabled = false;
        SpotifyStatus.Text = "Autorisation Spotify…";
        HintText.Text = "Termine l’autorisation dans ton navigateur.";
        SaveSettings();

        try
        {
            await _spotifyService.ConnectAsync(clientId);
            ConnectSpotifyButton.Content = "Reconnecter";
            SpotifyStatus.Text = "Spotify connecté";
            await RefreshSpotifyVolumeAsync();
        }
        catch (Exception ex)
        {
            SpotifyStatus.Text = "Connexion impossible";
            HintText.Text = "Connexion Spotify impossible : " + ex.Message;
        }
        finally
        {
            ConnectSpotifyButton.IsEnabled = true;
        }
    }

    private async Task ChangeSpotifyVolumeAsync(
        int delta, CancellationToken cancellationToken)
    {
        await _playerRequestLock.WaitAsync(cancellationToken);
        try
        {
            string clientId = SpotifyClientIdTextBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(clientId) || !_spotifyService.HasStoredTokens)
            {
                SpotifyStatus.Text = "À connecter";
                HintText.Text = "Saisis ton Client ID puis clique sur « Connecter Spotify ».";
                return;
            }

            SpotifyDevice? device = _activeSpotifyDevice;
            if (device == null
                || DateTimeOffset.UtcNow - _activeDeviceCheckedAt >= ActiveDeviceCacheDuration)
            {
                device = await _spotifyService.GetActiveDeviceAsync(
                    clientId, cancellationToken);
                _activeSpotifyDevice = device;
                _activeDeviceCheckedAt = DateTimeOffset.UtcNow;
            }

            if (device == null)
            {
                SpotifyStatus.Text = "Aucun appareil actif";
                HintText.Text = "Lance Spotify et démarre la lecture sur un appareil.";
                return;
            }

            int? currentVolume = _desiredSpotifyVolume ?? device.VolumePercent;
            if (currentVolume is not int volume)
            {
                SpotifyStatus.Text = "Volume indisponible";
                HintText.Text = "Spotify ne fournit pas le volume de cet appareil.";
                return;
            }

            int targetVolume = Math.Clamp(volume + delta, 0, 100);
            _desiredSpotifyVolume = targetVolume;
            ShowSpotifyVolume(device, targetVolume);
            await _spotifyService.SetVolumeAsync(
                clientId, device, targetVolume, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            SpotifyStatus.Text = "Spotify indisponible";
            HintText.Text = "Erreur Spotify : " + ex.Message;
        }
        finally
        {
            _playerRequestLock.Release();
        }
    }

    private async Task ExecutePlaybackCommandAsync(
        PlayerCommandType command, CancellationToken cancellationToken)
    {
        await _playerRequestLock.WaitAsync(cancellationToken);
        try
        {
            string clientId = SpotifyClientIdTextBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(clientId) || !_spotifyService.HasStoredTokens)
            {
                SpotifyStatus.Text = "À connecter";
                HintText.Text = "Saisis ton Client ID puis clique sur « Connecter Spotify ».";
                return;
            }

            switch (command)
            {
                case PlayerCommandType.Next:
                    await _spotifyService.SkipToNextAsync(
                        clientId, _activeSpotifyDevice, cancellationToken);
                    HintText.Text = "Piste suivante envoyée à Spotify.";
                    break;

                case PlayerCommandType.Previous:
                    await _spotifyService.SkipToPreviousAsync(
                        clientId, _activeSpotifyDevice, cancellationToken);
                    HintText.Text = "Piste précédente envoyée à Spotify.";
                    break;

                case PlayerCommandType.TogglePlayback:
                    SpotifyPlaybackState? state =
                        await _spotifyService.GetPlaybackStateAsync(
                            clientId, cancellationToken);

                    if (state == null)
                    {
                        _activeSpotifyDevice =
                            await _spotifyService.GetActiveDeviceAsync(
                                clientId, cancellationToken);
                        _activeDeviceCheckedAt = DateTimeOffset.UtcNow;

                        if (_activeSpotifyDevice == null)
                        {
                            SpotifyStatus.Text = "Aucun appareil actif";
                            HintText.Text = "Lance Spotify sur un appareil puis réessaie.";
                            return;
                        }

                        _isSpotifyPlaying = false;
                    }
                    else
                    {
                        _isSpotifyPlaying = state.IsPlaying;
                        if (state.Device != null)
                        {
                            _activeSpotifyDevice = state.Device;
                            _activeDeviceCheckedAt = DateTimeOffset.UtcNow;
                        }
                    }

                    bool pausePlayback = _isSpotifyPlaying.Value;
                    await _spotifyService.SetPlaybackStateAsync(
                        clientId, _activeSpotifyDevice, pausePlayback, cancellationToken);
                    _isSpotifyPlaying = !pausePlayback;
                    HintText.Text = pausePlayback
                        ? "Lecture mise en pause."
                        : "Lecture reprise.";
                    break;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            SpotifyStatus.Text = "Spotify indisponible";
            HintText.Text = "Erreur Spotify : " + ex.Message;
        }
        finally
        {
            _playerRequestLock.Release();
        }
    }

    private async Task RefreshSpotifyVolumeAsync()
    {
        string clientId = SpotifyClientIdTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(clientId) || !_spotifyService.HasStoredTokens)
        {
            SpotifyStatus.Text = "À connecter";
            VolumeText.Text = "—";
            return;
        }

        await _playerRequestLock.WaitAsync();
        try
        {
            SpotifyPlaybackState? playbackState =
                await _spotifyService.GetPlaybackStateAsync(clientId);
            _isSpotifyPlaying = playbackState?.IsPlaying;

            SpotifyDevice? device = playbackState?.Device;
            if (device == null || !device.IsActive)
                device = await _spotifyService.GetActiveDeviceAsync(clientId);

            _activeSpotifyDevice = device;
            _activeDeviceCheckedAt = DateTimeOffset.UtcNow;

            if (device?.VolumePercent is int volume)
            {
                if (_desiredSpotifyVolume is int desiredVolume)
                {
                    _activeSpotifyDevice = device;
                    SpotifyStatus.Text = string.IsNullOrWhiteSpace(device.Name)
                        ? "Spotify actif" : "Actif : " + device.Name;
                    ShowVolumeValue(desiredVolume);
                }
                else
                {
                    ShowSpotifyVolume(device, volume);
                }
            }
            else
            {
                _desiredSpotifyVolume = null;
                SpotifyStatus.Text = device == null
                    ? "Aucun appareil actif" : "Volume indisponible";
                VolumeBar.Value = 0;
                VolumeText.Text = "—";
                HintText.Text = device == null
                    ? "Lance Spotify et démarre la lecture sur un appareil."
                    : "Spotify ne fournit pas le volume de cet appareil.";
            }
        }
        catch (Exception ex)
        {
            SpotifyStatus.Text = "Connexion à vérifier";
            VolumeText.Text = "—";
            HintText.Text = "Erreur Spotify : " + ex.Message;
        }
        finally
        {
            _playerRequestLock.Release();
        }
    }

    private void ShowSpotifyVolume(SpotifyDevice device, int volume)
    {
        _activeSpotifyDevice = device;
        _desiredSpotifyVolume = volume;
        SpotifyStatus.Text = string.IsNullOrWhiteSpace(device.Name)
            ? "Spotify actif" : "Actif : " + device.Name;
        ShowVolumeValue(volume);
    }

    private void ShowVolumeValue(int volume)
    {
        VolumeBar.Value = volume;
        VolumeText.Text = volume + " %";
    }
}
