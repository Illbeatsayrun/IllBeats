using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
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

    private const byte VK_MEDIA_NEXT_TRACK = 0xB0;
    private const byte VK_MEDIA_PREV_TRACK = 0xB1;
    private const uint KEYEVENTF_KEYUP = 0x0002;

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

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    private const string LegacyDataDirectoryName = "SpotifyHotkeys";
    private static readonly string AppDataDirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "IllBeats");

    private HwndSource? _source;
    private readonly SpotifyService _spotifyService = new(Path.Combine(
        AppDataDirectoryPath, "spotify-tokens.bin"));
    private readonly SemaphoreSlim _playerRequestLock = new(1, 1);

    private KeyGesture _up =
        new(Key.Up, ModifierKeys.Control | ModifierKeys.Alt);

    private KeyGesture _down =
        new(Key.Down, ModifierKeys.Control | ModifierKeys.Alt);

    private KeyGesture _next =
        new(Key.PageDown, ModifierKeys.Control | ModifierKeys.Alt);

    private KeyGesture _previous =
        new(Key.PageUp, ModifierKeys.Control | ModifierKeys.Alt);

    private enum CapturedHotkey { None, Up, Down, Next, Previous }

    private CapturedHotkey _capturing;
    private bool _registeredUp;
    private bool _registeredDown;
    private bool _registeredNext;
    private bool _registeredPrevious;

    private int _step = 5;

    private readonly string _settingsPath = Path.Combine(
        AppDataDirectoryPath, "settings.json");

    private class Settings
    {
        public string UpKey { get; set; } = "Up";
        public int UpModifiers { get; set; } = (int)(ModifierKeys.Control | ModifierKeys.Alt);

        public string DownKey { get; set; } = "Down";
        public int DownModifiers { get; set; } = (int)(ModifierKeys.Control | ModifierKeys.Alt);

        public string NextKey { get; set; } = "PageDown";
        public int NextModifiers { get; set; } = (int)(ModifierKeys.Control | ModifierKeys.Alt);

        public string PreviousKey { get; set; } = "PageUp";
        public int PreviousModifiers { get; set; } = (int)(ModifierKeys.Control | ModifierKeys.Alt);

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

            if (Enum.TryParse<Key>(settings.UpKey, out var upKey))
                _up = new KeyGesture(upKey, (ModifierKeys)settings.UpModifiers);

            if (Enum.TryParse<Key>(settings.DownKey, out var downKey))
                _down = new KeyGesture(downKey, (ModifierKeys)settings.DownModifiers);

            if (Enum.TryParse<Key>(settings.NextKey, out var nextKey))
                _next = new KeyGesture(nextKey, (ModifierKeys)settings.NextModifiers);

            if (Enum.TryParse<Key>(settings.PreviousKey, out var previousKey))
                _previous = new KeyGesture(previousKey, (ModifierKeys)settings.PreviousModifiers);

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

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);

            var settings = new Settings
            {
                UpKey = _up.Key.ToString(),
                UpModifiers = (int)_up.Modifiers,
                DownKey = _down.Key.ToString(),
                DownModifiers = (int)_down.Modifiers,
                NextKey = _next.Key.ToString(),
                NextModifiers = (int)_next.Modifiers,
                PreviousKey = _previous.Key.ToString(),
                PreviousModifiers = (int)_previous.Modifiers,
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

    private void StartCapturing(CapturedHotkey hotkey, Button button)
    {
        _capturing = hotkey;
        button.Content = "En attente...";
        HintText.Text = "Appuie sur ta combinaison de touches. Échap pour annuler.";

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

        switch (_capturing)
        {
            case CapturedHotkey.Up: _up = gesture; break;
            case CapturedHotkey.Down: _down = gesture; break;
            case CapturedHotkey.Next: _next = gesture; break;
            case CapturedHotkey.Previous: _previous = gesture; break;
        }

        _capturing = CapturedHotkey.None;

        UpdateButtonLabels();

        HintText.Text = "Combinaison capturée. Clique sur Enregistrer les raccourcis.";

        e.Handled = true;
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var gestures = new[] { _up, _down, _next, _previous };
        if (gestures.Select(gesture => (gesture.Key, gesture.Modifiers)).Distinct().Count()
            != gestures.Length)
        {
            HintText.Text = "Les quatre raccourcis doivent être différents.";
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
            || !RegisterOne(handle, HOTKEY_PREVIOUS, _previous, out _registeredPrevious))
        {
            UnregisterAll(handle);
            return false;
        }

        UpdateButtonLabels();

        return true;
    }

    private static bool RegisterOne(
        IntPtr handle, int id, KeyGesture gesture, out bool registered)
    {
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

        _registeredUp = false;
        _registeredDown = false;
        _registeredNext = false;
        _registeredPrevious = false;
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
            _up.GetDisplayStringForCulture(
                System.Globalization.CultureInfo.CurrentCulture);

        DecreaseKeyButton.Content =
            _down.GetDisplayStringForCulture(
                System.Globalization.CultureInfo.CurrentCulture);
        NextKeyButton.Content =
            _next.GetDisplayStringForCulture(
                System.Globalization.CultureInfo.CurrentCulture);
        PreviousKeyButton.Content =
            _previous.GetDisplayStringForCulture(
                System.Globalization.CultureInfo.CurrentCulture);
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
                    ChangeSpotifyVolume(_step);
                    break;
                case HOTKEY_DOWN:
                    ChangeSpotifyVolume(-_step);
                    break;
                case HOTKEY_NEXT:
                    SendMediaKey(VK_MEDIA_NEXT_TRACK);
                    break;
                case HOTKEY_PREVIOUS:
                    SendMediaKey(VK_MEDIA_PREV_TRACK);
                    break;
            }

            handled = true;
        }

        return IntPtr.Zero;
    }

    private static void SendMediaKey(byte key)
    {
        keybd_event(key, 0, 0, UIntPtr.Zero);
        keybd_event(key, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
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

    private async void ChangeSpotifyVolume(int delta)
    {
        await _playerRequestLock.WaitAsync();
        try
        {
            string clientId = SpotifyClientIdTextBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(clientId) || !_spotifyService.HasStoredTokens)
            {
                SpotifyStatus.Text = "À connecter";
                HintText.Text = "Saisis ton Client ID puis clique sur « Connecter Spotify ».";
                return;
            }

            SpotifyDevice? device =
                await _spotifyService.GetActiveDeviceAsync(clientId);

            if (device == null)
            {
                SpotifyStatus.Text = "Aucun appareil actif";
                HintText.Text = "Lance Spotify et démarre la lecture sur un appareil.";
                VolumeText.Text = "—";
                return;
            }

            if (device.VolumePercent is not int currentVolume)
            {
                SpotifyStatus.Text = "Volume indisponible";
                VolumeText.Text = "—";
                HintText.Text = "Spotify ne fournit pas le volume de cet appareil.";
                return;
            }

            int targetVolume = Math.Clamp(currentVolume + delta, 0, 100);
            await _spotifyService.SetVolumeAsync(clientId, device, targetVolume);
            ShowSpotifyVolume(device, targetVolume);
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
            SpotifyDevice? device =
                await _spotifyService.GetActiveDeviceAsync(clientId);

            if (device?.VolumePercent is int volume)
            {
                ShowSpotifyVolume(device, volume);
            }
            else
            {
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
        SpotifyStatus.Text = string.IsNullOrWhiteSpace(device.Name)
            ? "Spotify actif" : "Actif : " + device.Name;
        VolumeBar.Value = volume;
        VolumeText.Text = volume + " %";
    }
}
