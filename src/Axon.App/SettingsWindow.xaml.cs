using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Axon.Core;
using ComboBox = System.Windows.Controls.ComboBox; // disambiguate from System.Windows.Forms.ComboBox (the tray uses WinForms)
using MessageBox = System.Windows.MessageBox;       // disambiguate from System.Windows.Forms.MessageBox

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

    private static readonly (string Label, uint Mods)[] Modifiers =
    {
        ("Ctrl+Shift", 0x0002 | 0x0004),
        ("Ctrl+Alt",   0x0002 | 0x0001),
        ("Alt+Shift",  0x0001 | 0x0004),
        ("Win+Shift",  0x0008 | 0x0004),
        ("Ctrl",       0x0002),
        ("Alt",        0x0001),
    };

    public SettingsWindow(AppSettings settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        InitializeComponent();
        PopulateHotkeyCombos();
        LoadFromSettings();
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
        EnableVisionActuationBox.IsChecked = _settings.EnableVisionActuation;

        WriteRootsBox.Text = string.Join(Environment.NewLine, _settings.ActionWriteRoots ?? Array.Empty<string>());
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

        _settings.AnthropicApiKey = SecretEdit.Resolve(AnthropicBox.Password, SecretPlaceholder, _settings.AnthropicApiKey);
        _settings.ElevenLabsApiKey = SecretEdit.Resolve(ElevenLabsBox.Password, SecretPlaceholder, _settings.ElevenLabsApiKey);
        _settings.AssemblyAiApiKey = SecretEdit.Resolve(AssemblyAiBox.Password, SecretPlaceholder, _settings.AssemblyAiApiKey);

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
        _settings.EnableVisionActuation = EnableVisionActuationBox.IsChecked == true;

        _settings.ActionWriteRoots = SettingsParse.SplitWriteRoots(WriteRootsBox.Text);

        if (!_settings.Save())
        {
            // The write failed (logged in AppSettings.Save). Don't falsely report success — keep the window
            // open so the user can retry rather than losing their just-entered keys silently.
            MessageBox.Show("Couldn't save your settings to disk. Check that the settings file isn't read-only " +
                "or open in another program, then try again.", "Axon — Settings",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        DialogResult = true;
        Close();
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

    private void UpdateHotkeyPreview()
    {
        if (HotkeyPreview is null) return; // fires during InitializeComponent before the field is wired
        uint mods = TagOf(ModifierBox) ?? 0;
        uint vk = TagOf(KeyBox) ?? 0;
        HotkeyPreview.Text = "Currently: " + SettingsHotkey.Describe(mods, vk);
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
}
