using System.Windows;
using Axon.Core;

namespace Axon;

/// <summary>
/// The §12 code-review modal for <c>run_powershell</c>. Shows the FULL script (the island chip can only render a
/// one-/two-line Detail, which would hide the code) plus a conservative effect summary, and returns the user's
/// Approve/Deny as <see cref="Window.DialogResult"/>. Constructed + shown by <c>App.OnConfirmationNeeded</c>, which
/// resolves the gate's <see cref="System.Threading.Tasks.TaskCompletionSource{TResult}"/> from the dialog result.
/// </summary>
public partial class CodeReviewWindow : Window
{
    public CodeReviewWindow(ConfirmationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        InitializeComponent();

        Title = "Axon — " + request.Title;
        TitleText.Text = request.Title;
        SummaryText.Text = request.Detail;
        ScriptText.Text = request.ArgsPreview; // the FULL script
    }

    private void OnApprove(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnDeny(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
