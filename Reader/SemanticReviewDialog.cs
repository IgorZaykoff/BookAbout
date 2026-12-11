// Открывает диалог смысловой проверки выбранного текста. Вывод замечаний связан с текущей парой
// исходного и обработанного материала.

using System.Windows;
using System.Windows.Controls;

namespace RetellsMello.Fb2Reader.TwoPages;

public static class SemanticReviewDialog
{
    public static void Show(Window owner, string fragment, Func<CancellationToken, Task<string>> check)
    {
        using var cancel = new CancellationTokenSource();
        var report = new TextBox
        {
            Text = "Gemma сверяет выбранный фрагмент…", IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(14), FontSize = 16
        };
        var window = new Window
        {
            Owner = owner, Title = fragment + " — смысловая сверка", Content = report,
            Width = Math.Min(800, SystemParameters.WorkArea.Width), Height = Math.Min(610, SystemParameters.WorkArea.Height),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var token = cancel.Token;
        window.Closed += (_, _) => cancel.Cancel();
        window.ContentRendered += Run;
        window.ShowDialog();

        async void Run(object? sender, EventArgs e)
        {
            window.ContentRendered -= Run;
            try
            {
                string result = await check(token);
                if (!token.IsCancellationRequested) report.Text = result;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested) report.Text = "Сверка не завершена. " + ex.Message;
            }
        }
    }
}
