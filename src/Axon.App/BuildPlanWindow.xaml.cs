using System.Windows;
using Axon.Core;

namespace Axon;

/// <summary>
/// The §12 plan-approval modal for <c>delegate_build</c>. The autonomy model is plan-approve-then-autonomous: ONE
/// up-front approval, then the build runs unattended. So this shows the FULL build brief Claude Code will receive
/// (the island chip can only render a one-/two-line Detail, which would hide it) plus where it runs and its
/// bounds, and returns the user's Approve/Deny as <see cref="Window.DialogResult"/>. Constructed + shown by
/// <c>App.OnConfirmationNeeded</c>, which resolves the gate's
/// <see cref="System.Threading.Tasks.TaskCompletionSource{TResult}"/> from the dialog result. Parallels
/// <see cref="CodeReviewWindow"/>.
/// </summary>
public partial class BuildPlanWindow : Window
{
    public BuildPlanWindow(ConfirmationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        InitializeComponent();

        Title = "Axon — " + request.Title;
        TitleText.Text = request.Title;
        SummaryText.Text = request.Detail;
        PlanText.Text = request.ArgsPreview; // the FULL build brief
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
