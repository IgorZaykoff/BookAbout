// Выводит расходы для запуска и для всей книги. Отложенное чтение накопленной суммы сверяется с
// текущим выбором книги.

using System.Globalization;

namespace BookForm;

public partial class BookSettingsForm
{
    private readonly Label bookLunaStatus = new()
    {
        Dock = DockStyle.Bottom, Height = 24, Visible = false, AutoEllipsis = true,
        Padding = new(8, 0, 8, 0), TextAlign = ContentAlignment.MiddleLeft,
        ForeColor = Color.FromArgb(60, 80, 105), AccessibleName = "Расходы Luna по книге"
    };
    private int bookLunaView;
    private LunaSpend? desktopLunaTotal, desktopFictionTotal;

    private BookLunaAccounting TrackLunaSpend(BookDocument book, bool showImmediately)
    {
        int view = ++bookLunaView;
        bookLunaStatus.Visible = false;
        string folder = Path.Combine(ResultStore.DefaultRoot, "books", TextIndex.For(book).BookId);
        return new(folder, new Progress<BookLunaSpend>(value =>
        {
            if (!IsDisposed && !Disposing && view == bookLunaView && ReferenceEquals(book, LoadedBook))
                ShowLunaSpend(value);
        }), showImmediately);
    }

    private async Task RestoreLunaSpend(BookDocument book, string folder)
    {
        int view = ++bookLunaView;
        bookLunaStatus.Visible = false;
        fictionCost.Text = "";
        desktopLunaTotal = desktopFictionTotal = null;
        var (total, fiction, terra) = await Task.Run(() => (BookLunaAccounting.RestoreBook(folder), BookLunaAccounting.RestoreBook(folder, fiction: true), desktop!=null && HasLegacyTerra(folder)));
        if (!IsDisposed && !Disposing && view == bookLunaView && ReferenceEquals(book, LoadedBook))
        {
            desktopFictionTotal=fiction;
            desktopIncludesTerra=terra;
            fictionCost.Text = FormatSpend("Пересказ", new(LunaSpend.Empty, fiction ?? LunaSpend.Empty));
        }
        if (!IsDisposed && !Disposing && view == bookLunaView && ReferenceEquals(book, LoadedBook) && total != null)
            ShowLunaSpend(new(LunaSpend.Empty, total));
    }

    private void ShowLunaSpend(BookLunaSpend value)
    {
        desktopLunaTotal=value.Book;
        bookLunaStatus.Text = FormatSpend("Luna", value);
        bookLunaStatus.Visible = true;
    }

    private static string FormatSpend(string label, BookLunaSpend value)
    {
        static string Money(LunaSpend cost) => (cost.Unknown > 0 ? "от " : "") + "$" + cost.Usd.ToString("F6", CultureInfo.InvariantCulture);
        string pending = value.Run.Pending > 0 ? $" · запросов в работе: {value.Run.Pending}" : "";
        string unknown = value.Book.Unknown > 0 ? $" · без данных о цене: {value.Book.Unknown}" : "";
        return $"{label} · за запуск {Money(value.Run)} · учтено по книге {Money(value.Book)}" + pending + unknown;
    }
}
