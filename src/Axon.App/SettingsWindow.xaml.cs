using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Axon.Core;
using Axon.Perception;
using ComboBox = System.Windows.Controls.ComboBox; // disambiguate from System.Windows.Forms.ComboBox (the tray uses WinForms)
using MessageBox = System.Windows.MessageBox;       // disambiguate from System.Windows.Forms.MessageBox
using Button = System.Windows.Controls.Button;      // disambiguate from System.Windows.Forms.Button (the MCP rows use WPF buttons)

namespace Axon;

/// <summary>
/// The tray-opened settings UI (Batch 6 onboarding). Loads the shared <see cref="AppSettings"/> into controls,
/// and on Save writes them back + persists via <see cref="AppSettings.Save()"/> (which DPAPI-re-encrypts the
/// secret fields). A secret box is seeded with <see cref="SecretPlaceholder"/> when a key already exists and is
/// only overwritten when the user actually retypes it (<see cref="SecretEdit.Resolve"/>), so toggling an
/// unrelated setting never clobbers a saved API key. No orchestrator/companion access — it only mutates the
/// shared settings object; most fields take effect on the next launch.
/// </summary>
public partial class SettingsWindow : Window
{
    /// <summary>Shown in a secret box when a key is already saved. U+2022 bullets — never a valid API key, so it can't collide.</summary>
    internal const string SecretPlaceholder = "••••••••";

    private readonly AppSettings _settings;
    private readonly McpHost? _mcp; // null when MCP is off or failed to start — the section degrades to read-only
    private readonly Axon.Storage.ClipboardHistoryStore? _clipboardHistoryStore; // null in tests/older call sites — "Purge all now" degrades to a no-op-safe disabled button
    private readonly Axon.Storage.RecallStore? _recallStore; // null in tests/older call sites — recall "Purge all" degrades to a disabled button (workstream F1)
    private readonly Action? _connectSpotify; // W10: null in tests/older call sites — the Spotify "Connect" button degrades to a disabled-with-message no-op
    private readonly System.Collections.Generic.IReadOnlyList<Axon.Core.ToolDescriptor> _toolDescriptors; // W12: drives the Data & privacy egress-disclosure list; empty (never null) when constructed pre-registry

    /// <summary>One row in the MCP servers list.</summary>
    public sealed class McpServerRow
    {
        public string Name { get; init; } = "";
        public string StatusLine { get; init; } = "";
        public bool Enabled { get; init; }
        /// <summary>OAuth servers show a "Sign out" button (deletes the saved token).</summary>
        public bool IsOAuth { get; init; }
        public System.Windows.Visibility SignOutVisibility =>
            IsOAuth ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    }

    /// <summary>One card in the "Add from catalog" list.</summary>
    public sealed class McpCatalogRow
    {
        public Mcp.McpCatalogEntry Entry { get; init; } = null!;
        public string Title => Entry.Title;
        public string Blurb => Entry.Blurb;
        public string Provenance => Entry.Provenance;
        public string AuthSummary => Entry.AuthKind switch
        {
            Mcp.McpAuthKind.None => "No sign-in",
            Mcp.McpAuthKind.OAuth => "Sign in via browser",
            Mcp.McpAuthKind.OAuthClientId => "Browser sign-in (your OAuth client)",
            Mcp.McpAuthKind.ApiKey => "API key",
            _ => "",
        };
    }

    // ── Kokoro speaker table (11 voices) ──────────────────────────────────────────────────────────
    private static readonly (int Id, string Label)[] KokoroSpeakers =
    {
        (0, "af (American female, general)"),
        (1, "af_bella (American female, warm)"),
        (2, "af_nicole (American female, soft)"),
        (3, "af_sarah (American female, natural) — default"),
        (4, "af_sky (American female, bright)"),
        (5, "am_adam (American male)"),
        (6, "am_michael (American male, deep)"),
        (7, "bf_emma (British female)"),
        (8, "bf_isabella (British female, elegant)"),
        (9, "bm_george (British male)"),
        (10, "bm_lewis (British male, warm)"),
    };

    private static readonly (string Label, uint Mods)[] Modifiers =
    {
        ("Ctrl+Shift", 0x0002 | 0x0004),
        ("Ctrl+Alt",   0x0002 | 0x0001),
        ("Alt+Shift",  0x0001 | 0x0004),
        ("Win+Shift",  0x0008 | 0x0004),
        ("Ctrl",       0x0002),
        ("Alt",        0x0001),
    };

    public SettingsWindow(AppSettings settings, McpHost? mcp = null, Axon.Storage.ClipboardHistoryStore? clipboardHistoryStore = null,
        Axon.Storage.RecallStore? recallStore = null, Action? connectSpotify = null,
        System.Collections.Generic.IReadOnlyList<Axon.Core.ToolDescriptor>? toolDescriptors = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _mcp = mcp;
        _clipboardHistoryStore = clipboardHistoryStore;
        _recallStore = recallStore;
        _connectSpotify = connectSpotify;
        _toolDescriptors = toolDescriptors ?? Array.Empty<Axon.Core.ToolDescriptor>();
        InitializeComponent();
        PopulateHotkeyCombos();
        PopulateLocalVoiceCombo();
        LoadFromSettings();
        UpdateSttPanelVisibility();
        UpdateKokoroPanelVisibility();
        UpdateModelInstallStatus();
        RefreshMcpList();
        ClipboardPurgeButton.IsEnabled = _clipboardHistoryStore is not null;
        RecallPurgeButton.IsEnabled = _recallStore is not null;
    }

    private void PopulateLocalVoiceCombo()
    {
        LocalVoiceCombo.Items.Clear();
        LocalVoiceCombo.Items.Add(new ComboBoxItem { Content = "Auto (recommended) — Kokoro if your CPU can stream it, else Piper", Tag = "auto" });
        LocalVoiceCombo.Items.Add(new ComboBoxItem { Content = "Kokoro (free, on-device, 11 voices, high quality)", Tag = "kokoro" });
        foreach (var (id, label) in KokoroSpeakers)
        {
            LocalVoiceCombo.Items.Add(new ComboBoxItem
            {
                Content = $"  Kokoro: {label}",
                Tag = $"kokoro-sid-{id}",
            });
        }
        LocalVoiceCombo.Items.Add(new ComboBoxItem { Content = "Piper (free, on-device, ~64 MB, single voice)", Tag = "piper" });
    }

    private void UpdateSttPanelVisibility()
    {
        bool isLocal = SttLocalRadio.IsChecked == true;
        bool isAssembly = SttAssemblyRadio.IsChecked == true;
        SttLocalPanel.Visibility = isLocal ? Visibility.Visible : Visibility.Collapsed;
        SttAssemblyPanel.Visibility = isAssembly ? Visibility.Visible : Visibility.Collapsed;
        // SttWindowsRadio needs neither panel — free, no key, no download.
    }

    private void UpdateKokoroPanelVisibility()
    {
        // Show Kokoro status/download for any Kokoro-backed selection. Auto MAY use Kokoro (if installed and
        // fast enough on this CPU), so keep the status/download visible there too.
        bool isPiper = SelectedLocalVoice() == "piper";
        KokoroPanel.Visibility = isPiper ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateModelInstallStatus()
    {
        // STT model status
        if (LocalSttService.IsModelInstalled)
        {
            SttModelStatus.Text = "Parakeet TDT 0.6B v2 — installed";
            SttModelStatus.Foreground = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0x4A, 0xDE, 0x80));
            SttDownloadButton.IsEnabled = false;
            SttDownloadButton.Content = "Installed";
        }
        else
        {
            SttModelStatus.Text = "Parakeet TDT 0.6B v2 — not installed (~640 MB)";
            SttModelStatus.Foreground = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0x8C, 0x8C, 0x97));
            SttDownloadButton.IsEnabled = true;
            SttDownloadButton.Content = "Download";
        }

        // Kokoro model status
        string kokoroDir = KokoroTtsService.GetModelDir();
        if (KokoroTtsService.IsModelInstalled(kokoroDir))
        {
            KokoroModelStatus.Text = "Kokoro int8 en v0.19 — installed";
            KokoroModelStatus.Foreground = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0x4A, 0xDE, 0x80));
            KokoroDownloadButton.IsEnabled = false;
            KokoroDownloadButton.Content = "Installed";
        }
        else
        {
            KokoroModelStatus.Text = "Kokoro int8 ~99 MB — not installed";
            KokoroModelStatus.Foreground = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0x8C, 0x8C, 0x97));
            KokoroDownloadButton.IsEnabled = true;
            KokoroDownloadButton.Content = "Download";
        }
    }

    private string SelectedLocalVoice()
    {
        if (LocalVoiceCombo.SelectedItem is ComboBoxItem { Tag: string tag })
        {
            if (tag == "auto") return "auto";
            if (tag == "piper") return "piper";
            return "kokoro"; // all kokoro-sid-N variants and "kokoro"
        }
        return "auto";
    }

    private int SelectedKokoroSpeakerId()
    {
        if (LocalVoiceCombo.SelectedItem is ComboBoxItem { Tag: string tag } &&
            tag.StartsWith("kokoro-sid-", StringComparison.Ordinal) &&
            int.TryParse(tag.AsSpan("kokoro-sid-".Length), out int sid))
            return sid;
        return 0; // default (KokoroTtsService will apply its own default sid=3)
    }

    private void PopulateHotkeyCombos()
    {
        foreach (var (label, mods) in Modifiers)
            ModifierBox.Items.Add(new ComboBoxItem { Content = label, Tag = mods });

        void AddKey(string label, uint vk) => KeyBox.Items.Add(new ComboBoxItem { Content = label, Tag = vk });
        AddKey("Space", 0x20);
        for (uint f = 0; f < 12; f++) AddKey($"F{f + 1}", 0x70 + f);   // F1..F12 = 0x70..0x7B
        for (uint c = 'A'; c <= 'Z'; c++) AddKey(((char)c).ToString(), c); // A..Z = 0x41..0x5A
    }

    private void LoadFromSettings()
    {
        AnthropicBox.Password = HasSecret(_settings.AnthropicApiKey) ? SecretPlaceholder : "";
        ElevenLabsBox.Password = HasSecret(_settings.ElevenLabsApiKey) ? SecretPlaceholder : "";
        AssemblyAiBox.Password = HasSecret(_settings.AssemblyAiApiKey) ? SecretPlaceholder : "";
        VoiceIdBox.Text = _settings.ElevenLabsVoiceId;

        // STT provider — "windows" (free, no download) is the DEFAULT; also covers a blank/legacy value.
        bool sttAssembly = string.Equals(_settings.SttProvider, "assemblyai", StringComparison.OrdinalIgnoreCase);
        bool sttLocal = string.Equals(_settings.SttProvider, "local", StringComparison.OrdinalIgnoreCase);
        SttAssemblyRadio.IsChecked = sttAssembly;
        SttLocalRadio.IsChecked = sttLocal;
        SttWindowsRadio.IsChecked = !sttAssembly && !sttLocal;

        // TTS provider — "windows" (free, no download) is the DEFAULT; "elevenlabs" is the explicit
        // premium opt-in; "local" (Kokoro/Piper) is the explicit on-device-model opt-in.
        bool ttsEleven = string.Equals(_settings.TtsProvider, "elevenlabs", StringComparison.OrdinalIgnoreCase);
        bool ttsLocal = string.Equals(_settings.TtsProvider, "local", StringComparison.OrdinalIgnoreCase);
        TtsElevenRadio.IsChecked = ttsEleven;
        TtsLocalRadio.IsChecked = ttsLocal;
        TtsWindowsRadio.IsChecked = !ttsEleven && !ttsLocal;

        // Local voice
        string lv = _settings.LocalVoice ?? "auto";
        int kokoroSid = _settings.KokoroSpeakerId;
        if (string.Equals(lv, "auto", StringComparison.OrdinalIgnoreCase))
        {
            SelectComboByTag(LocalVoiceCombo, "auto");
        }
        else if (string.Equals(lv, "piper", StringComparison.OrdinalIgnoreCase))
        {
            SelectComboByTag(LocalVoiceCombo, "piper");
        }
        else if (kokoroSid > 0)
        {
            // Explicit Kokoro with a chosen speaker → select the specific speaker row
            if (!SelectComboByTag(LocalVoiceCombo, $"kokoro-sid-{kokoroSid}"))
                SelectComboByTag(LocalVoiceCombo, "kokoro");
        }
        else
        {
            SelectComboByTag(LocalVoiceCombo, "kokoro");
        }

        // Wire radio change handlers AFTER setting initial value to avoid spurious refreshes
        SttWindowsRadio.Checked += (_, _) => { UpdateSttPanelVisibility(); };
        SttLocalRadio.Checked += (_, _) => { UpdateSttPanelVisibility(); };
        SttAssemblyRadio.Checked += (_, _) => { UpdateSttPanelVisibility(); };

        SelectByTag(ModifierBox, _settings.HotkeyModifiers, $"0x{_settings.HotkeyModifiers:X}");
        SelectByTag(KeyBox, _settings.HotkeyVirtualKey, SettingsHotkey.Describe(0, _settings.HotkeyVirtualKey));
        UpdateHotkeyPreview();

        RouterModelBox.Text = _settings.RouterModel;
        ReasoningModelBox.Text = _settings.ReasoningModel;
        ClaudeModelBox.Text = _settings.ClaudeModel;
        MaxSpendBox.Text = _settings.MaxSpendUsd.ToString(CultureInfo.InvariantCulture);

        EnableWakeWordBox.IsChecked = _settings.EnableWakeWord;

        EnableFollowUpWindowBox.IsChecked = _settings.EnableFollowUpWindow;
        EnableEpisodicMemoryBox.IsChecked = _settings.EnableEpisodicMemory;
        EnableEmpathicVoiceBox.IsChecked = _settings.EnableEmpathicVoice;
        EnableModelEscalationBox.IsChecked = _settings.EnableModelEscalation;
        EnableStreamingTtsBox.IsChecked = _settings.EnableStreamingTts;
        EnableSkillsBox.IsChecked = _settings.EnableSkills;
        EnableWebBox.IsChecked = _settings.EnableWeb;
        EnableCodeExecutionBox.IsChecked = _settings.EnableCodeExecution;
        EnableComputerUseBox.IsChecked = _settings.EnableComputerUse;
        EnableVisionActuationBox.IsChecked = _settings.EnableVisionActuation;

        WriteRootsBox.Text = string.Join(Environment.NewLine, _settings.ActionWriteRoots ?? Array.Empty<string>());

        EnableMcpBox.IsChecked = _settings.EnableMcp;

        SpotifyClientIdBox.Text = _settings.SpotifyClientId;
        SpotifyStatusText.Text = string.IsNullOrWhiteSpace(_settings.SpotifyRefreshToken) ? "Not connected" : "Connected";
        EnableWatchersBox.IsChecked = _settings.EnableWatchers;
        EnableDelegatedBuildsBox.IsChecked = _settings.EnableDelegatedBuilds;

        // ── You & assistant ──
        UserNameBox.Text = _settings.UserName;
        UserCityBox.Text = _settings.UserCity;
        EnableProactiveBox.IsChecked = _settings.EnableProactive;
        BriefingTimeBox.Text = _settings.ProactiveBriefingTime;
        QuietStartBox.Text = _settings.ProactiveQuietStartHour.ToString(CultureInfo.InvariantCulture);
        QuietEndBox.Text = _settings.ProactiveQuietEndHour.ToString(CultureInfo.InvariantCulture);
        EnableProactiveVoiceForegroundBox.IsChecked = _settings.EnableProactiveVoiceForeground;
        ProactiveRespectFocusAssistBox.IsChecked = _settings.ProactiveRespectFocusAssist;
        ProactiveRespectFullscreenBox.IsChecked = _settings.ProactiveRespectFullscreen;
        ProactiveSuppressWhileLockedBox.IsChecked = _settings.ProactiveSuppressWhileLocked;
        ProactiveMinIdleSecondsBox.Text = _settings.ProactiveMinIdleSeconds.ToString(CultureInfo.InvariantCulture);
        EnableScreenContextBox.IsChecked = _settings.EnableScreenContext;
        EnableClipboardHistoryBox.IsChecked = _settings.EnableClipboardHistory;
        bool themeIsHud = string.Equals(_settings.BoardTheme, "hud", StringComparison.OrdinalIgnoreCase);
        bool themeIsOps = string.Equals(_settings.BoardTheme, "ops", StringComparison.OrdinalIgnoreCase);
        ThemeHudRadio.IsChecked = themeIsHud;
        ThemeOpsRadio.IsChecked = themeIsOps && !themeIsHud;
        ThemeTerminalRadio.IsChecked = !themeIsHud && !themeIsOps;

        // ── Data & privacy (W12) ──
        EgressRowsList.ItemsSource = EgressDisclosure.AsDisplayLines(EgressDisclosure.AllRows(_toolDescriptors));
        DemoBoardNewsBox.IsChecked = _settings.DemoBoardNewsEnabled;
        DemoBoardMarketBox.IsChecked = _settings.DemoBoardMarketEnabled;
        DemoBoardWeatherBox.IsChecked = _settings.DemoBoardWeatherEnabled;
        DemoBoardFilesBox.IsChecked = _settings.DemoBoardFilesEnabled;
        DemoBoardPortfolioBox.IsChecked = _settings.DemoBoardPortfolioEnabled;
        ClipboardRetentionDaysBox.Text = _settings.ClipboardRetentionDays.ToString(CultureInfo.InvariantCulture);
        EnableRecallBox.IsChecked = _settings.EnableRecall;
        RecallRetentionDaysBox.Text = _settings.RecallRetentionDays.ToString(CultureInfo.InvariantCulture);
        RecallExcludedAppsBox.Text = _settings.RecallExcludedApps;

        // Start-on-login: the registry IS the truth here, not an AppSettings field — a hand-removed Run
        // entry (e.g. via Task Manager's Startup tab) must read as OFF even if nothing else changed.
        StartOnLoginBox.IsChecked = StartupRegistration.IsEnabled();

        // ── Remote access (phone) ──
        RemoteSignalingUrlBox.Text = _settings.RemoteSignalingUrl;
        RemoteHostedShellUrlBox.Text = _settings.RemoteHostedShellUrl;
        RemoteRtcTurnServersBox.Text = _settings.RemoteRtcTurnServers;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        // Validate the spend cap UP FRONT — a non-empty but unparseable/negative value must not be silently
        // ignored (it's a §12 money control). Block the save and tell the user rather than reporting success.
        bool spendValid = string.IsNullOrWhiteSpace(MaxSpendBox.Text) ||
            (decimal.TryParse(MaxSpendBox.Text, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsedSpend) && parsedSpend >= 0);
        if (!spendValid)
        {
            MessageBox.Show("Max spend must be a number ≥ 0 (e.g. 5.00).", "Axon — Settings",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            MaxSpendBox.Focus();
            return;
        }

        // Daily briefing — validate the time UP FRONT (same pattern as the spend cap above): a checked-but-
        // unparseable time must not silently disable the feature or write garbage into settings.json. Reuses
        // the SAME parser the "set_briefing_schedule" voice tool uses, so a time that works by voice also
        // works here and vice versa.
        bool proactiveOn = EnableProactiveBox.IsChecked == true;
        TimeOnly briefingTime = default;
        if (proactiveOn && !SetBriefingScheduleTool.TryParseClock(BriefingTimeBox.Text, out briefingTime))
        {
            MessageBox.Show("Briefing time must be a clock time like '8', '7:30am', or '08:00'.", "Axon — Settings",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            BriefingTimeBox.Focus();
            return;
        }

        if (!int.TryParse(QuietStartBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int quietStart) ||
            quietStart < 0 || quietStart > 23)
        {
            MessageBox.Show("Quiet hours start must be a whole hour from 0 to 23.", "Axon — Settings",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            QuietStartBox.Focus();
            return;
        }
        if (!int.TryParse(QuietEndBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int quietEnd) ||
            quietEnd < 0 || quietEnd > 23)
        {
            MessageBox.Show("Quiet hours end must be a whole hour from 0 to 23.", "Axon — Settings",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            QuietEndBox.Focus();
            return;
        }
        if (!int.TryParse(ProactiveMinIdleSecondsBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int proactiveMinIdleSeconds) ||
            proactiveMinIdleSeconds < 0)
        {
            MessageBox.Show("Minimum idle seconds must be a whole number ≥ 0.", "Axon — Settings",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            ProactiveMinIdleSecondsBox.Focus();
            return;
        }

        // Honesty parity with the set_briefing_schedule voice tool: a briefing time inside quiet hours
        // silently slips or never fires — say so here too (informational; the save still proceeds, same
        // semantics as the voice tool which saves and warns).
        if (proactiveOn)
        {
            string conflict = SetBriefingScheduleTool.DescribeQuietConflict(briefingTime, quietStart, quietEnd);
            if (conflict.Length > 0)
                MessageBox.Show(conflict.Trim(), "Axon — Settings", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        // Clipboard history retention — validate UP FRONT (same pattern as quiet hours above): a checked-but-
        // unparseable value must not silently disable the feature or write garbage into settings.json.
        if (!int.TryParse(ClipboardRetentionDaysBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int clipboardRetentionDays) ||
            clipboardRetentionDays < 1 || clipboardRetentionDays > 365)
        {
            MessageBox.Show("Clipboard history retention must be a whole number of days from 1 to 365.",
                "Axon — Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
            ClipboardRetentionDaysBox.Focus();
            return;
        }

        // Recall retention — validate UP FRONT, same pattern as clipboard retention above.
        if (!int.TryParse(RecallRetentionDaysBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int recallRetentionDays) ||
            recallRetentionDays < 1 || recallRetentionDays > 365)
        {
            MessageBox.Show("Recall retention must be a whole number of days from 1 to 365.",
                "Axon — Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
            RecallRetentionDaysBox.Focus();
            return;
        }

        // Remote access (phone) — light shape validation; empty stays empty (feature off, unchanged behavior).
        string remoteSignalingUrl = RemoteSignalingUrlBox.Text?.Trim() ?? "";
        string remoteHostedShellUrl = RemoteHostedShellUrlBox.Text?.Trim() ?? "";
        string remoteTurnServersJson = RemoteRtcTurnServersBox.Text?.Trim() ?? "";
        if (remoteSignalingUrl.Length > 0 && !LooksLikeUrl(remoteSignalingUrl))
        {
            MessageBox.Show("Signaling relay URL doesn't look like a URL (e.g. wss://relay.example.com).",
                "Axon — Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
            RemoteSignalingUrlBox.Focus();
            return;
        }
        if (remoteHostedShellUrl.Length > 0 && !LooksLikeUrl(remoteHostedShellUrl))
        {
            MessageBox.Show("Hosted phone shell URL doesn't look like a URL (e.g. https://axon.pages.dev).",
                "Axon — Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
            RemoteHostedShellUrlBox.Focus();
            return;
        }
        if (remoteTurnServersJson.Length > 0 && !IsValidJsonArray(remoteTurnServersJson))
        {
            MessageBox.Show(
                "TURN servers must be a valid JSON array (e.g. [{\"urls\":\"turn:host:3478\",\"username\":\"u\",\"credential\":\"p\"}]) or left blank.",
                "Axon — Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
            RemoteRtcTurnServersBox.Focus();
            return;
        }

        _settings.AnthropicApiKey = SecretEdit.Resolve(AnthropicBox.Password, SecretPlaceholder, _settings.AnthropicApiKey);
        _settings.ElevenLabsApiKey = SecretEdit.Resolve(ElevenLabsBox.Password, SecretPlaceholder, _settings.ElevenLabsApiKey);
        _settings.AssemblyAiApiKey = SecretEdit.Resolve(AssemblyAiBox.Password, SecretPlaceholder, _settings.AssemblyAiApiKey);

        // STT provider
        _settings.SttProvider = SttLocalRadio.IsChecked == true ? "local"
            : SttAssemblyRadio.IsChecked == true ? "assemblyai" : "windows";

        // TTS provider
        _settings.TtsProvider = TtsLocalRadio.IsChecked == true ? "local"
            : TtsElevenRadio.IsChecked == true ? "elevenlabs" : "windows";

        // Local voice. Only OVERWRITE the Kokoro speaker id when a specific "Kokoro: <speaker>" row is
        // chosen — picking Auto/Piper/plain-Kokoro must NOT wipe a previously selected Kokoro speaker.
        _settings.LocalVoice = SelectedLocalVoice();
        if (LocalVoiceCombo.SelectedItem is ComboBoxItem { Tag: string lvTag } &&
            lvTag.StartsWith("kokoro-sid-", StringComparison.Ordinal))
            _settings.KokoroSpeakerId = SelectedKokoroSpeakerId();

        if (!string.IsNullOrWhiteSpace(VoiceIdBox.Text))
            _settings.ElevenLabsVoiceId = VoiceIdBox.Text.Trim();

        if (TagOf(ModifierBox) is uint mods) _settings.HotkeyModifiers = mods;
        if (TagOf(KeyBox) is uint vk) _settings.HotkeyVirtualKey = vk;

        if (!string.IsNullOrWhiteSpace(RouterModelBox.Text)) _settings.RouterModel = RouterModelBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(ReasoningModelBox.Text)) _settings.ReasoningModel = ReasoningModelBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(ClaudeModelBox.Text)) _settings.ClaudeModel = ClaudeModelBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(MaxSpendBox.Text) &&
            decimal.TryParse(MaxSpendBox.Text, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal spend) && spend >= 0)
            _settings.MaxSpendUsd = spend;

        _settings.EnableWakeWord = EnableWakeWordBox.IsChecked == true;
        _settings.EnableFollowUpWindow = EnableFollowUpWindowBox.IsChecked == true;
        _settings.EnableEpisodicMemory = EnableEpisodicMemoryBox.IsChecked == true;
        _settings.EnableEmpathicVoice = EnableEmpathicVoiceBox.IsChecked == true;
        _settings.EnableModelEscalation = EnableModelEscalationBox.IsChecked == true;
        _settings.EnableStreamingTts = EnableStreamingTtsBox.IsChecked == true;
        _settings.EnableSkills = EnableSkillsBox.IsChecked == true;
        _settings.EnableWeb = EnableWebBox.IsChecked == true;
        _settings.EnableCodeExecution = EnableCodeExecutionBox.IsChecked == true;
        _settings.EnableComputerUse = EnableComputerUseBox.IsChecked == true;
        _settings.EnableVisionActuation = EnableVisionActuationBox.IsChecked == true;
        _settings.EnableWatchers = EnableWatchersBox.IsChecked == true;
        _settings.EnableDelegatedBuilds = EnableDelegatedBuildsBox.IsChecked == true;
        _settings.SpotifyClientId = SpotifyClientIdBox.Text?.Trim() ?? "";

        _settings.ActionWriteRoots = SettingsParse.SplitWriteRoots(WriteRootsBox.Text);
        _settings.EnableMcp = EnableMcpBox.IsChecked == true;

        // ── You & assistant ──
        _settings.UserName = UserNameBox.Text?.Trim() ?? "";
        _settings.UserCity = UserCityBox.Text?.Trim() ?? "";
        if (proactiveOn)
        {
            _settings.EnableProactive = true;
            _settings.ProactiveBriefingTime = briefingTime.ToString("HH:mm", CultureInfo.InvariantCulture);
        }
        else
        {
            // Mirrors set_briefing_schedule's "off" behavior: clear the time too, so the field and the
            // switch never drift apart on a re-open.
            _settings.EnableProactive = false;
            _settings.ProactiveBriefingTime = "";
        }
        _settings.ProactiveQuietStartHour = quietStart;
        _settings.ProactiveQuietEndHour = quietEnd;
        _settings.EnableProactiveVoiceForeground = EnableProactiveVoiceForegroundBox.IsChecked == true;
        _settings.ProactiveRespectFocusAssist = ProactiveRespectFocusAssistBox.IsChecked == true;
        _settings.ProactiveRespectFullscreen = ProactiveRespectFullscreenBox.IsChecked == true;
        _settings.ProactiveSuppressWhileLocked = ProactiveSuppressWhileLockedBox.IsChecked == true;
        _settings.ProactiveMinIdleSeconds = proactiveMinIdleSeconds;
        _settings.EnableScreenContext = EnableScreenContextBox.IsChecked == true;
        _settings.EnableClipboardHistory = EnableClipboardHistoryBox.IsChecked == true;
        _settings.BoardTheme = ThemeHudRadio.IsChecked == true ? "hud"
            : ThemeOpsRadio.IsChecked == true ? "ops"
            : "terminal";
        _settings.DemoBoardNewsEnabled = DemoBoardNewsBox.IsChecked == true;
        _settings.DemoBoardMarketEnabled = DemoBoardMarketBox.IsChecked == true;
        _settings.DemoBoardWeatherEnabled = DemoBoardWeatherBox.IsChecked == true;
        _settings.DemoBoardFilesEnabled = DemoBoardFilesBox.IsChecked == true;
        _settings.DemoBoardPortfolioEnabled = DemoBoardPortfolioBox.IsChecked == true;
        _settings.ClipboardRetentionDays = clipboardRetentionDays;
        _settings.EnableRecall = EnableRecallBox.IsChecked == true;
        _settings.RecallRetentionDays = recallRetentionDays;
        _settings.RecallExcludedApps = (RecallExcludedAppsBox.Text ?? "").Trim();

        // ── Remote access (phone) ──
        _settings.RemoteSignalingUrl = remoteSignalingUrl;
        _settings.RemoteHostedShellUrl = remoteHostedShellUrl;
        _settings.RemoteRtcTurnServers = remoteTurnServersJson;

        if (!_settings.Save())
        {
            // The write failed (logged in AppSettings.Save). Don't falsely report success — keep the window
            // open so the user can retry rather than losing their just-entered keys silently.
            MessageBox.Show("Couldn't save your settings to disk. Check that the settings file isn't read-only " +
                "or open in another program, then try again.", "Axon — Settings",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        // Start on login — the registry is the source of truth (not an AppSettings field), so only touch it
        // when the checkbox actually disagrees with the current registry state. Swallow-and-surface: a failed
        // registry write (locked-down HKCU, group policy) degrades to a warning, not a lost settings save —
        // everything else above already persisted successfully.
        bool wantStartOnLogin = StartOnLoginBox.IsChecked == true;
        if (wantStartOnLogin != StartupRegistration.IsEnabled())
        {
            string exePath = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName
                ?? System.Reflection.Assembly.GetExecutingAssembly().Location;
            if (!StartupRegistration.SetEnabled(wantStartOnLogin, exePath))
                MessageBox.Show(
                    "Couldn't update the Windows startup entry (registry access was denied). The rest of your settings were still saved.",
                    "Axon — Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        DialogResult = true;
        Close();
    }

    /// <summary>Loose "is this a URL we can use" shape check (absolute, http/https/ws/wss scheme) — never
    /// throws. Internal for tests: pins the accept/reject boundary against a regression.</summary>
    internal static bool LooksLikeUrl(string s) =>
        Uri.TryCreate(s, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" or "wss" or "ws";

    /// <summary>True if <paramref name="json"/> parses as a JSON ARRAY (the TURN-servers shape); never throws.
    /// Internal for tests.</summary>
    internal static bool IsValidJsonArray(string json)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnKeyLink(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
        catch { }
        e.Handled = true;
    }

    private void OnHotkeyChanged(object sender, SelectionChangedEventArgs e) => UpdateHotkeyPreview();

    private void OnLocalVoiceChanged(object sender, SelectionChangedEventArgs e) => UpdateKokoroPanelVisibility();

    private async void OnDownloadSttModel(object sender, RoutedEventArgs e)
    {
        // Clicking Download IS the consent for the large local model pull (W3: Axon stays lightweight by
        // default — see AppSettings.VoiceModelsDownloadConsented).
        _settings.VoiceModelsDownloadConsented = true;
        try { _settings.Save(); } catch { /* best effort — the download still proceeds */ }

        SttDownloadButton.IsEnabled = false;
        SttDownloadButton.Content = "Downloading...";
        SttDownloadProgress.Visibility = Visibility.Visible;
        SttDownloadProgress.Text = "Starting download...";
        try
        {
            await LocalSttService.EnsureInstalledAsync(
                progress: (downloaded, total) =>
                {
                    Dispatcher.InvokeAsync(() =>
                    {
                        if (total > 0)
                            SttDownloadProgress.Text = $"Downloading... {downloaded / 1_048_576.0:0.0} MB / {total / 1_048_576.0:0.0} MB";
                        else
                            SttDownloadProgress.Text = $"Downloading... {downloaded / 1_048_576.0:0.0} MB";
                    });
                },
                ct: System.Threading.CancellationToken.None);
            SttDownloadProgress.Text = "Download complete.";
            UpdateModelInstallStatus();
        }
        catch (Exception ex)
        {
            SttDownloadProgress.Text = $"Download failed: {ex.Message}";
            SttDownloadButton.IsEnabled = true;
            SttDownloadButton.Content = "Retry";
        }
    }

    private async void OnDownloadKokoroModel(object sender, RoutedEventArgs e)
    {
        // Clicking Download IS the consent for the large local model pull (W3: Axon stays lightweight by
        // default — see AppSettings.VoiceModelsDownloadConsented).
        _settings.VoiceModelsDownloadConsented = true;
        try { _settings.Save(); } catch { /* best effort — the download still proceeds */ }

        KokoroDownloadButton.IsEnabled = false;
        KokoroDownloadButton.Content = "Downloading...";
        KokoroDownloadProgress.Visibility = Visibility.Visible;
        KokoroDownloadProgress.Text = "Starting download...";
        try
        {
            // KokoroTtsService.EnsureInstalledAsync is internal (via SpeakAsync). We trigger it by
            // constructing a service with a throwaway settings object, which downloads on first SpeakAsync.
            // Use the public EnsureInstalledAsync workaround via a background call.
            await Task.Run(async () =>
            {
                // KokoroTtsService downloads lazily inside SpeakAsync. We expose a download seam via a
                // dedicated helper on the service — call it directly.
                await KokoroTtsService.EnsureInstalledPublicAsync(
                    progress: (downloaded, total) =>
                    {
                        Dispatcher.InvokeAsync(() =>
                        {
                            if (total > 0)
                                KokoroDownloadProgress.Text = $"Downloading... {downloaded / 1_048_576.0:0.0} MB / {total / 1_048_576.0:0.0} MB";
                            else
                                KokoroDownloadProgress.Text = $"Downloading... {downloaded / 1_048_576.0:0.0} MB";
                        });
                    },
                    ct: System.Threading.CancellationToken.None);
            });
            KokoroDownloadProgress.Text = "Download complete.";
            UpdateModelInstallStatus();
        }
        catch (Exception ex)
        {
            KokoroDownloadProgress.Text = $"Download failed: {ex.Message}";
            KokoroDownloadButton.IsEnabled = true;
            KokoroDownloadButton.Content = "Retry";
        }
    }

    private void UpdateHotkeyPreview()
    {
        if (HotkeyPreview is null) return; // fires during InitializeComponent before the field is wired
        uint mods = TagOf(ModifierBox) ?? 0;
        uint vk = TagOf(KeyBox) ?? 0;
        HotkeyPreview.Text = "Currently: " + SettingsHotkey.Describe(mods, vk);
    }

    // ── MCP servers section ────────────────────────────────────────────────────────────────────────

    private void RefreshMcpList()
    {
        var rows = new List<McpServerRow>();
        if (_mcp is not null)
        {
            foreach (var s in _mcp.Servers)
            {
                var st = _mcp.GetStatus(s.Name);
                rows.Add(new McpServerRow
                {
                    Name = s.Name,
                    Enabled = s.Enabled,
                    StatusLine = DescribeStatus(s, st),
                    IsOAuth = st.IsOAuth,
                });
            }
        }
        McpServerList.ItemsSource = rows;
        McpEmptyHint.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool _catalogPopulated;
    private void PopulateCatalogOnce()
    {
        if (_catalogPopulated || _mcp is null) return;
        _catalogPopulated = true;
        CatalogList.ItemsSource = _mcp.Catalog.Select(e => new McpCatalogRow { Entry = e }).ToList();
    }

    private static string DescribeStatus(Mcp.McpServerEntry entry, Mcp.McpServerStatus st)
    {
        string kind = entry.ServerType == Mcp.McpServerType.Stdio
            ? $"stdio: {entry.Command}"
            : $"{entry.ServerType.ToString().ToLowerInvariant()}: {entry.Url}";
        string state = st.State switch
        {
            Mcp.McpConnState.Connected => $"connected, {st.ToolCount} tool(s)",
            Mcp.McpConnState.Crashed => "crashed — Reconnect to retry",
            Mcp.McpConnState.NeedsSignIn => "needs sign-in — Reconnect to open your browser",
            Mcp.McpConnState.NotConnected => "connecting / awaiting consent",
            Mcp.McpConnState.Disabled => "disabled",
            _ => "unknown",
        };
        return $"{kind}  •  {state}";
    }

    /// <summary>Immediately deletes every clipboard-history entry (no confirm-typed text — a single Yes/No,
    /// same weight as removing an MCP server) and reports how many were removed.</summary>
    private async void OnPurgeClipboardHistory(object sender, RoutedEventArgs e)
    {
        if (_clipboardHistoryStore is null) return;
        if (MessageBox.Show("Permanently delete your entire clipboard history on this PC?", "Axon — Settings",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        try
        {
            int removed = await _clipboardHistoryStore.PurgeAllAsync();
            MessageBox.Show(removed == 0 ? "Clipboard history was already empty." : $"Cleared {removed} clipboard {(removed == 1 ? "entry" : "entries")}.",
                "Axon — Settings", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Couldn't clear clipboard history: {ex.Message}", "Axon — Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Immediately deletes every recall row on this PC (a single Yes/No), then reports how many were
    /// removed. The core privacy control — nothing captured leaves the device, and this wipes it all now.</summary>
    private async void OnPurgeRecall(object sender, RoutedEventArgs e)
    {
        if (_recallStore is null) return;
        if (MessageBox.Show("Permanently delete your entire recall timeline (everything captured about what was on screen) on this PC?",
                "Axon — Settings", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        try
        {
            int removed = await _recallStore.PurgeAllAsync();
            MessageBox.Show(removed == 0 ? "Recall timeline was already empty." : $"Deleted {removed} recall {(removed == 1 ? "moment" : "moments")}.",
                "Axon — Settings", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Couldn't clear recall: {ex.Message}", "Axon — Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnSpotifyConnect(object sender, RoutedEventArgs e)
    {
        if (_connectSpotify is null)
        {
            MessageBox.Show("Spotify isn't wired up in this session -- restart Axon and try again.",
                "Axon — Spotify", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _connectSpotify();
        SpotifyStatusText.Text = "Connecting… check the tray notification.";
    }

    private async void OnMcpToggleEnabled(object sender, RoutedEventArgs e)
    {
        if (_mcp is null || (sender as System.Windows.Controls.Primitives.ToggleButton)?.Tag is not string name) return;
        bool enable = (sender as System.Windows.Controls.Primitives.ToggleButton)?.IsChecked == true;
        try { await _mcp.SetEnabledAsync(name, enable); }
        catch (Exception ex) { MessageBox.Show($"Couldn't change '{name}': {ex.Message}", "Axon — MCP", MessageBoxButton.OK, MessageBoxImage.Warning); }
        RefreshMcpList();
    }

    private async void OnMcpReconnect(object sender, RoutedEventArgs e)
    {
        if (_mcp is null || (sender as Button)?.Tag is not string name) return;
        try { await _mcp.ReconnectAsync(name); }
        catch (Exception ex) { MessageBox.Show($"Reconnect failed for '{name}': {ex.Message}", "Axon — MCP", MessageBoxButton.OK, MessageBoxImage.Warning); }
        RefreshMcpList();
    }

    private async void OnMcpRemove(object sender, RoutedEventArgs e)
    {
        if (_mcp is null || (sender as Button)?.Tag is not string name) return;
        if (MessageBox.Show($"Remove the MCP server '{name}' from mcp.json?", "Axon — MCP",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        try { await _mcp.RemoveAsync(name); }
        catch (Exception ex) { MessageBox.Show($"Couldn't remove '{name}': {ex.Message}", "Axon — MCP", MessageBoxButton.OK, MessageBoxImage.Warning); }
        RefreshMcpList();
    }

    private async void OnMcpSignOut(object sender, RoutedEventArgs e)
    {
        if (_mcp is null || (sender as Button)?.Tag is not string name) return;
        try { await _mcp.SignOutAsync(name); }
        catch (Exception ex) { MessageBox.Show($"Couldn't sign out of '{name}': {ex.Message}", "Axon — MCP", MessageBoxButton.OK, MessageBoxImage.Warning); }
        RefreshMcpList();
    }

    // ── Add from catalog ────────────────────────────────────────────────────────

    private void OnMcpShowCatalog(object sender, RoutedEventArgs e)
    {
        PopulateCatalogOnce();
        CatalogPanel.Visibility = CatalogPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void OnMcpAddFromCatalog(object sender, RoutedEventArgs e)
    {
        if (_mcp is null || (sender as Button)?.Tag is not Mcp.McpCatalogEntry entry) return;

        // Runtime probe: if the entry is stdio and requires uvx, surface an actionable note before proceeding.
        if (!string.IsNullOrWhiteSpace(entry.Command))
        {
            string? runtimeNote = Mcp.McpRuntimeProbe.NoteFor(entry.Command);
            if (runtimeNote is not null)
            {
                ShowMcpAddStatus(runtimeNote, error: true);
                return;
            }
        }

        string? apiKey = null, clientId = null, clientSecret = null, userBaseUrl = null;

        // UrlPrompt: ask for a user-supplied base URL (e.g. Home Assistant address) before the key.
        if (!string.IsNullOrWhiteSpace(entry.UrlPrompt))
        {
            userBaseUrl = PromptForSecret(entry.UrlPrompt, entry.AuthNote);
            if (string.IsNullOrWhiteSpace(userBaseUrl)) return; // cancelled
        }

        // ApiKey + OAuthClientId entries need a one-field prompt. A tiny inline dialog keeps the flow one-click-ish.
        if (entry.AuthKind == Mcp.McpAuthKind.ApiKey)
        {
            apiKey = PromptForSecret(entry.ApiKeyLabel ?? "API key",
                // Show AuthNote only if we didn't already show it in the UrlPrompt dialog.
                string.IsNullOrWhiteSpace(entry.UrlPrompt) ? entry.AuthNote : null);
            if (string.IsNullOrWhiteSpace(apiKey)) return; // cancelled
        }
        else if (entry.AuthKind == Mcp.McpAuthKind.OAuthClientId)
        {
            clientId = PromptForSecret("OAuth client ID", entry.AuthNote);
            if (string.IsNullOrWhiteSpace(clientId)) return;
            clientSecret = PromptForSecret("OAuth client secret (optional — leave blank if none)", null);
        }
        // Stdio servers that take a client-id + secret PAIR via named env vars (the SERVER does its own browser
        // OAuth, e.g. Google Workspace): two sequential prompts — a non-secret Client ID, then a secret Client
        // secret. Both are required; they land in the entry's named env vars via ToServerEntry.
        else if (!string.IsNullOrWhiteSpace(entry.OAuthClientIdEnvVar))
        {
            clientId = PromptForSecret("Google OAuth Client ID (from your Desktop-app OAuth client)", entry.AuthNote);
            if (string.IsNullOrWhiteSpace(clientId)) return; // cancelled
            clientSecret = PromptForSecret("Google OAuth Client secret", null);
            if (string.IsNullOrWhiteSpace(clientSecret)) return; // cancelled — secret is required here
        }

        try
        {
            await _mcp.AddFromCatalogAsync(entry, apiKey, clientId, clientSecret, userBaseUrl);
            ShowMcpAddStatus($"Added {entry.Title}. Approve its tools in the consent dialog" +
                (entry.AuthKind is Mcp.McpAuthKind.OAuth or Mcp.McpAuthKind.OAuthClientId ? " (a browser window will open to sign in)." : "."), error: false);
        }
        catch (Mcp.McpConfigException ex) { ShowMcpAddStatus(ex.Message, error: true); }
        catch (Exception ex) { ShowMcpAddStatus($"Added {entry.Title}, but could not connect: {ex.Message}", error: true); }
        finally { RefreshMcpList(); }
    }

    /// <summary>A minimal modal text prompt (no extra XAML window). Returns null on cancel.</summary>
    private string? PromptForSecret(string label, string? note)
    {
        var win = new Window
        {
            Title = "Axon — MCP",
            Width = 460, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1B, 0x1B, 0x20)),
            ResizeMode = ResizeMode.NoResize,
        };
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = label, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xEC, 0xEC, 0xF0)), FontFamily = new System.Windows.Media.FontFamily("Segoe UI"), FontSize = 13, Margin = new Thickness(0, 0, 0, 6) });
        if (!string.IsNullOrWhiteSpace(note))
            panel.Children.Add(new TextBlock { Text = note, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x8C, 0x8C, 0x97)), FontFamily = new System.Windows.Media.FontFamily("Segoe UI"), FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
        var input = new System.Windows.Controls.TextBox { FontFamily = new System.Windows.Media.FontFamily("Consolas"), Margin = new Thickness(0, 0, 0, 12) };
        panel.Children.Add(input);
        var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        var ok = new Button { Content = "OK", MinWidth = 80, Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
        var cancel = new Button { Content = "Cancel", MinWidth = 80, IsCancel = true };
        string? result = null;
        ok.Click += (_, _) => { result = input.Text; win.DialogResult = true; };
        buttons.Children.Add(ok); buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        win.Content = panel;
        input.Focus();
        return win.ShowDialog() == true ? result : null;
    }

    // ── Registry search ─────────────────────────────────────────────────────────

    private async void OnMcpRegistrySearch(object sender, RoutedEventArgs e)
    {
        if (_mcp is null) return;
        string q = RegistrySearchBox.Text?.Trim() ?? "";
        RegistryStatus.Text = "Searching the MCP registry…";
        RegistryStatus.Visibility = Visibility.Visible;
        RegistryResultsList.ItemsSource = null;
        try
        {
            var client = new Mcp.McpRegistryClient();
            var results = await client.SearchAsync(q, limit: 20);
            RegistryResultsList.ItemsSource = results.Select(r => new RegistryRow { Result = r }).ToList();
            RegistryStatus.Text = results.Count == 0 ? "No matching servers found." : $"{results.Count} result(s). Pick one to add it.";
        }
        catch (Mcp.McpRegistryException ex)
        {
            // Network failure degrades to a friendly message; the catalog above still works offline.
            RegistryStatus.Text = $"Couldn't reach the registry ({ex.Message}). The catalog above still works offline.";
        }
    }

    public sealed class RegistryRow
    {
        public Mcp.McpRegistryResult Result { get; init; } = null!;
        public string DisplayName => Result.DisplayName;
        public string Description => Result.Description;
        public string SubLine => Result.RuntimeNote ?? (Result.Addable?.ServerType == Mcp.McpServerType.Stdio ? "Runs locally via Node/Python" : "Remote server");
        public bool CanAdd => Result.Addable is not null && Result.RuntimeNote is null;
        public System.Windows.Visibility AddVisibility => CanAdd ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnMcpAddFromRegistry(object sender, RoutedEventArgs e)
    {
        if (_mcp is null || (sender as Button)?.Tag is not Mcp.McpRegistryResult result || result.Addable is null) return;
        try
        {
            var config = Mcp.McpConfig.FromEntries(new[] { result.Addable });
            var names = _mcp.AddViaConfig(config);
            foreach (var name in names) await _mcp.ReconnectAsync(name);
            ShowMcpAddStatus($"Added {result.DisplayName}. Approve its tools in the consent dialog.", error: false);
        }
        catch (Exception ex) { ShowMcpAddStatus($"Added, but could not connect: {ex.Message}", error: true); }
        finally { RefreshMcpList(); }
    }

    private async void OnMcpAddServer(object sender, RoutedEventArgs e)
    {
        if (_mcp is null)
        {
            ShowMcpAddStatus("MCP is off — enable it and restart, then add servers.", error: true);
            return;
        }
        string snippet = McpAddBox.Text;
        Mcp.McpConfig parsed;
        try
        {
            // Validate (and normalise the three accepted shapes) before touching the live config.
            parsed = Mcp.McpConfig.ParseAddSnippet(snippet);
        }
        catch (Mcp.McpConfigException ex)
        {
            ShowMcpAddStatus(ex.Message, error: true);
            return;
        }

        McpAddButton.IsEnabled = false;
        ShowMcpAddStatus("Validated. Adding + dry-run connecting…", error: false);
        try
        {
            // Persist + merge into the live config.
            var names = _mcp.AddViaConfig(parsed);
            // Dry-run connect each added server (also runs consent for its tools).
            foreach (var name in names)
                await _mcp.ReconnectAsync(name);
            ShowMcpAddStatus($"Added {string.Join(", ", names)}. Approve its tools in the consent dialog.", error: false);
            McpAddBox.Clear();
        }
        catch (Exception ex)
        {
            ShowMcpAddStatus($"Added, but could not connect: {ex.Message}", error: true);
        }
        finally
        {
            McpAddButton.IsEnabled = true;
            RefreshMcpList();
        }
    }

    private void OnMcpOpenJson(object sender, RoutedEventArgs e)
    {
        try
        {
            string path = Mcp.McpConfig.DefaultPath;
            // Ensure the file exists so the editor has something to open (write an empty skeleton if absent).
            if (!System.IO.File.Exists(path))
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                System.IO.File.WriteAllText(path, "{\n  \"mcpServers\": {}\n}\n");
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Couldn't open mcp.json: {ex.Message}", "Axon — MCP", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ShowMcpAddStatus(string text, bool error)
    {
        McpAddStatus.Text = text;
        McpAddStatus.Foreground = new System.Windows.Media.SolidColorBrush(error
            ? System.Windows.Media.Color.FromRgb(0xE2, 0x8C, 0x6A)
            : System.Windows.Media.Color.FromRgb(0x8C, 0x8C, 0x97));
        McpAddStatus.Visibility = Visibility.Visible;
    }

    private static bool HasSecret(string? v) => !string.IsNullOrWhiteSpace(v);

    private static uint? TagOf(ComboBox box) =>
        box.SelectedItem is ComboBoxItem { Tag: uint v } ? v : null;

    /// <summary>Selects the item whose Tag matches <paramref name="value"/>; if none, adds a "(custom)" item carrying the live value so an unusual saved hotkey isn't lost.</summary>
    private static void SelectByTag(ComboBox box, uint value, string customLabel)
    {
        foreach (var obj in box.Items)
            if (obj is ComboBoxItem { Tag: uint v } item && v == value)
            {
                box.SelectedItem = item;
                return;
            }
        var custom = new ComboBoxItem { Content = $"{customLabel} (custom)", Tag = value };
        box.Items.Add(custom);
        box.SelectedItem = custom;
    }

    /// <summary>Selects the ComboBox item whose Tag (as string) equals <paramref name="tag"/>. Returns true when found.</summary>
    private static bool SelectComboByTag(ComboBox box, string tag)
    {
        foreach (var obj in box.Items)
            if (obj is ComboBoxItem { Tag: string t } item && t == tag)
            {
                box.SelectedItem = item;
                return true;
            }
        return false;
    }
}
