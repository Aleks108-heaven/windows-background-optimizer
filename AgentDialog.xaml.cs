using System.Windows;

namespace BgOptimizer;

public enum AgentChoice { None, Restrain, Stop, KeepOff, Explain }

/// <summary>
/// Shows what starts a program and keeps it running, and offers the three things that can be done about it. It changes
/// nothing itself: it returns the choice, and the caller asks for confirmation with the exact list first.
/// </summary>
public partial class AgentDialog : Window
{
    public sealed record Row(string Title, string Detail);

    private AgentChoice _choice = AgentChoice.None;

    private AgentDialog(string title, string hint, IReadOnlyList<Row> rows, string actions, string close,
        string restrain, string stop, string keepOff, bool canRestrain, bool canStop, bool canKeepOff)
    {
        InitializeComponent();
        TitleText.Text = title;
        HintText.Text = hint;
        ItemsList.ItemsSource = rows;
        ActionsText.Text = actions;
        CloseButton.Content = close;
        RestrainButton.Content = restrain;
        StopButton.Content = stop;
        KeepOffButton.Content = keepOff;
        ExplainButton.Content = Localization.Loc.Instance["Ag_Explain"];
        ExplainButton.ToolTip = Localization.Loc.Instance["Ag_ExplainHint"];
        RestrainButton.IsEnabled = canRestrain;
        StopButton.IsEnabled = canStop;
        KeepOffButton.IsEnabled = canKeepOff;
        Loaded += (_, _) => CloseButton.Focus(); // a stray Enter closes, never acts
    }

    public static AgentChoice Show(Window owner, string title, string hint, IReadOnlyList<Row> rows, string actions, string close,
        string restrain, string stop, string keepOff, bool canRestrain, bool canStop, bool canKeepOff)
    {
        var dialog = new AgentDialog(title, hint, rows, actions, close, restrain, stop, keepOff, canRestrain, canStop, canKeepOff) { Owner = owner };
        dialog.ShowDialog();
        return dialog._choice;
    }

    private void Choose(AgentChoice choice) { _choice = choice; DialogResult = true; }
    private void Close_Click(object sender, RoutedEventArgs e) => DialogResult = false;
    private void Restrain_Click(object sender, RoutedEventArgs e) => Choose(AgentChoice.Restrain);
    private void Stop_Click(object sender, RoutedEventArgs e) => Choose(AgentChoice.Stop);
    private void KeepOff_Click(object sender, RoutedEventArgs e) => Choose(AgentChoice.KeepOff);
    private void Explain_Click(object sender, RoutedEventArgs e) => Choose(AgentChoice.Explain);
}
