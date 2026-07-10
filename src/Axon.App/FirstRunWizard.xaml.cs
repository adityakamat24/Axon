using System.Net.Http;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Axon.Core;
using Axon.Perception;

namespace Axon;

/// <summary>
/// The first-run wizard — the BYOK trust moment. Three cards: (1) what Axon is + the three trust facts
/// (keys stay local, you pay providers directly, everything is logged on-device); (2) keys with "get a key"
/// deep links, soft format checks (<see cref="KeyFormat"/> — warn, never block) and a per-key live Test
/// against $0 metadata endpoints; (3) the engineered first success ("hold the hotkey, say: what can you do?").
/// Writes into the shared <see cref="AppSettings"/> and saves. Shown by EnsureConfigured on a genuine first
/// run (SettingsWindow remains the editor for everything after).
/// </summary>
public partial class FirstRunWizard : Window
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly AppSettings _settings;

    public FirstRunWizard(AppSettings settings, string hotkeyDescription)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        InitializeComponent();
        HotkeyText.Text = hotkeyDescription;
        DragBar.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch { } } };
    }

    // ── Card navigation ──
    private void ShowCard(UIElement card, string dots)
    {
        CardTrust.Visibility = ReferenceEquals(card, CardTrust) ? Visibility.Visible : Visibility.Collapsed;
        CardKeys.Visibility = ReferenceEquals(card, CardKeys) ? Visibility.Visible : Visibility.Collapsed;
        CardSuccess.Visibility = ReferenceEquals(card, CardSuccess) ? Visibility.Visible : Visibility.Collapsed;
        StepDots.Text = dots;
    }

    private void OnNextFromTrust(object sender, RoutedEventArgs e) => ShowCard(CardKeys, "○●○");
    private void OnBackToTrust(object sender, RoutedEventArgs e) => ShowCard(CardTrust, "●○○");
    private void OnBackToKeys(object sender, RoutedEventArgs e) => ShowCard(CardKeys, "○●○");

    private void OnNextFromKeys(object sender, RoutedEventArgs e)
    {
        // Soft shape warnings (never block — providers change formats; Test is the real check).
        if (KeyFormat.Anthropic(AnthropicBox.Password) == KeyFormat.Verdict.Empty)
        {
            SetStatus(AnthropicStatus, "An Anthropic key is required — Axon can't think without it.", ok: false);
            return;
        }
        if (KeyFormat.Anthropic(AnthropicBox.Password) == KeyFormat.Verdict.LooksWrong)
            SetStatus(AnthropicStatus, "That doesn't look like an Anthropic key (they start with sk-ant-) — continuing anyway.", ok: false);

        _settings.AnthropicApiKey = AnthropicBox.Password.Trim();
        if (!string.IsNullOrWhiteSpace(ElevenBox.Password)) _settings.ElevenLabsApiKey = ElevenBox.Password.Trim();
        if (!string.IsNullOrWhiteSpace(AssemblyBox.Password)) _settings.AssemblyAiApiKey = AssemblyBox.Password.Trim();
        ApplyOptionalProfile(_settings, WizardNameBox.Text, WizardCityBox.Text);
        _settings.Save();
        ShowCard(CardSuccess, "○○●");
    }

    /// <summary>Blank fields are left untouched (skip is a valid choice — never overwrite a name/city already
    /// set some other way with an empty string). Internal + pure so tests can pin the behavior without
    /// exercising the real AppSettings.Save() disk write that OnNextFromKeys performs.</summary>
    internal static void ApplyOptionalProfile(AppSettings settings, string? name, string? city)
    {
        if (!string.IsNullOrWhiteSpace(name)) settings.UserName = name.Trim();
        if (!string.IsNullOrWhiteSpace(city)) settings.UserCity = city.Trim();
    }

    private void OnFinish(object sender, RoutedEventArgs e)
    {
        // W9: proactive is opt-in - ASK via a real (default-unchecked) checkbox, not a stated fact.
        bool proactiveOn = ProactiveConsentCheck.IsChecked == true;
        _settings.EnableProactive = proactiveOn;
        _settings.ProactiveBriefingTime = proactiveOn && SetBriefingScheduleTool.TryParseClock(ProactiveTimeBox.Text, out var briefingTime)
            ? briefingTime.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)
            : (proactiveOn ? "08:00" : "");
        _settings.ProactiveConsentNoticePending = false; // this WAS the consent - never ask again for a fresh install
        try { _settings.Save(); } catch (Exception ex) { Logger.Log($"[Wizard] proactive choice save failed: {ex.Message}"); }

        DialogResult = true;
        Close();
    }

    private void OnLink(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
        catch { }
        e.Handled = true;
    }

    // ── Voice model download ──

    private bool _voiceDownloadRunning;

    private async void OnDownloadVoiceModels(object sender, RoutedEventArgs e)
    {
        if (_voiceDownloadRunning) return;
        _voiceDownloadRunning = true;

        // W3: clicking Download IS the consent for the large local voice-model pulls (Parakeet ~640 MB,
        // Kokoro ~99 MB) - set it now so a later retry never re-prompts and the App.xaml.cs startup
        // auto-download gate (which checks this same flag) sees it as soon as this wizard closes. Skip leaves it false.
        _settings.VoiceModelsDownloadConsented = true;
        try { _settings.Save(); } catch (Exception ex) { Logger.Error($"[Onboarding] consent save failed: {ex.Message}"); }

        WizardDownloadVoiceButton.IsEnabled = false;
        WizardSkipVoiceButton.IsEnabled = false;
        WizardVoiceProgress.Visibility = Visibility.Visible;
        WizardVoiceProgress.Text = "Starting download...";

        var cts = new System.Threading.CancellationTokenSource();
        try
        {
            // Download Kokoro TTS first (~99 MB)
            bool kokoroAlready = KokoroTtsService.IsModelInstalled(KokoroTtsService.GetModelDir());
            if (!kokoroAlready)
            {
                WizardVoiceProgress.Text = "Downloading Kokoro TTS (~99 MB)...";
                await KokoroTtsService.EnsureInstalledPublicAsync(
                    progress: (downloaded, total) =>
                    {
                        Dispatcher.Invoke(() =>
                        {
                            if (total > 0)
                                WizardVoiceProgress.Text = $"Kokoro TTS: {downloaded / 1_048_576L} / {total / 1_048_576L} MB";
                            else
                                WizardVoiceProgress.Text = $"Kokoro TTS: {downloaded / 1_048_576L} MB downloaded...";
                        });
                    },
                    ct: cts.Token).ConfigureAwait(false);
            }

            // Download Parakeet STT next (~640 MB)
            bool sttAlready = LocalSttService.IsModelInstalled;
            if (!sttAlready)
            {
                Dispatcher.Invoke(() => WizardVoiceProgress.Text = "Downloading Parakeet STT (~640 MB)...");
                await LocalSttService.EnsureInstalledAsync(
                    progress: (downloaded, total) =>
                    {
                        Dispatcher.Invoke(() =>
                        {
                            if (total > 0)
                                WizardVoiceProgress.Text = $"Parakeet STT: {downloaded / 1_048_576L} / {total / 1_048_576L} MB";
                            else
                                WizardVoiceProgress.Text = $"Parakeet STT: {downloaded / 1_048_576L} MB downloaded...";
                        });
                    },
                    ct: cts.Token).ConfigureAwait(false);
            }

            Dispatcher.Invoke(() =>
            {
                WizardVoiceProgress.Text = "Voice models ready. Axon will hear and speak entirely on-device.";
                WizardVoiceProgress.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4A, 0xDE, 0x80));
                WizardDownloadVoiceButton.Content = "Downloaded";
                WizardDownloadVoiceButton.IsEnabled = false;
                WizardSkipVoiceButton.IsEnabled = true;
                WizardSkipVoiceButton.Content = "Continue";
            });
        }
        catch (Exception ex)
        {
            Dispatcher.Invoke(() =>
            {
                WizardVoiceProgress.Text = $"Download failed: {ex.Message} — you can retry in Settings.";
                WizardVoiceProgress.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE2, 0xC3, 0x6A));
                WizardDownloadVoiceButton.Content = "Retry download";
                WizardDownloadVoiceButton.IsEnabled = true;
                WizardSkipVoiceButton.IsEnabled = true;
            });
        }
        finally
        {
            _voiceDownloadRunning = false;
        }
    }

    private void OnSkipVoiceDownload(object sender, RoutedEventArgs e)
    {
        // No-op: user skips model download; they can do it in Settings later.
        // If the button has been relabeled to "Continue" after a successful download, this is also fine.
        WizardVoiceProgress.Visibility = Visibility.Collapsed;
    }

    // ── Live key tests ($0 metadata endpoints; result inline) ──

    private async void OnTestAnthropic(object sender, RoutedEventArgs e) =>
        await TestKeyAsync(TestAnthropic, AnthropicStatus, async () =>
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/v1/models");
            req.Headers.Add("x-api-key", AnthropicBox.Password.Trim());
            req.Headers.Add("anthropic-version", "2023-06-01");
            using var resp = await Http.SendAsync(req);
            return resp.IsSuccessStatusCode;
        });

    private async void OnTestEleven(object sender, RoutedEventArgs e) =>
        await TestKeyAsync(TestEleven, ElevenStatus, async () =>
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.elevenlabs.io/v1/user");
            req.Headers.Add("xi-api-key", ElevenBox.Password.Trim());
            using var resp = await Http.SendAsync(req);
            return resp.IsSuccessStatusCode;
        });

    private async void OnTestAssembly(object sender, RoutedEventArgs e) =>
        await TestKeyAsync(TestAssembly, AssemblyStatus, async () =>
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.assemblyai.com/v2/transcript?limit=1");
            req.Headers.Add("authorization", AssemblyBox.Password.Trim());
            using var resp = await Http.SendAsync(req);
            return resp.IsSuccessStatusCode;
        });

    private static async Task TestKeyAsync(System.Windows.Controls.Button button, System.Windows.Controls.TextBlock status,
        Func<Task<bool>> probe)
    {
        button.IsEnabled = false;
        var original = button.Content;
        button.Content = "…";
        try
        {
            bool ok = await probe();
            SetStatus(status, ok ? "✓ key works" : "✗ rejected — check the key (or the account's billing)", ok);
        }
        catch (Exception)
        {
            SetStatus(status, "✗ couldn't reach the API — check your connection", ok: false);
        }
        finally
        {
            button.Content = original;
            button.IsEnabled = true;
        }
    }

    private static void SetStatus(System.Windows.Controls.TextBlock status, string text, bool ok)
    {
        status.Inlines.Clear();
        status.Inlines.Add(new System.Windows.Documents.Run(text));
        status.Foreground = ok ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4A, 0xDE, 0x80))
                               : new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE2, 0xC3, 0x6A));
    }
}
