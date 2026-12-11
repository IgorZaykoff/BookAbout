// Показывает две версии выбранного фрагмента рядом. Выбор в общем списке одновременно меняет материал
// в обеих панелях.

using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
namespace RetellsMello.Fb2Reader.TwoPages;

public sealed class FragmentReaderWindow : Window
{
    public FragmentReaderWindow(string title,string[] items,int selected,Func<int,bool,string> rtf,
        string leftTitle="Разметка эмбеддера",string rightTitle="После рассмотрения Gemma 12B")
        : this(title,items,selected,rtf,leftTitle,rightTitle,null,null) { }

    public FragmentReaderWindow(string title,string[] items,int selected,Func<int,bool,string> rtf,
        string leftTitle,string rightTitle,Func<int,bool>? canReview,Func<int,CancellationToken,Task<string>>? check)
    {
        Title=title+" — фрагменты"; Width=1380; Height=850; MinWidth=760;
        var layout=new Grid {Margin=new Thickness(12)};
        layout.ColumnDefinitions.Add(new(){Width=new GridLength(195)});
        layout.ColumnDefinitions.Add(new());layout.ColumnDefinitions.Add(new());
        var side=new DockPanel();layout.Children.Add(side);
        var list=new ListBox{ItemsSource=items};
        var review=new Button{Content="Смысловая сверка",Margin=new Thickness(0,8,0,0),Padding=new Thickness(4)};
        if(check!=null)
        {
            DockPanel.SetDock(review,Dock.Bottom);side.Children.Add(review);
            review.Click+=(_,_)=>{
                int i=list.SelectedIndex;
                if(i>=0 && canReview?.Invoke(i)!=false)
                    SemanticReviewDialog.Show(this,items[i],token=>check(i,token));
            };
        }
        side.Children.Add(list);
        RichTextBox Pane(int column,string heading)
        {
            var panel=new DockPanel{Margin=new Thickness(8,0,0,0)};
            var header=new TextBlock{Text=heading,FontSize=17,Margin=new Thickness(0,0,0,8)};
            DockPanel.SetDock(header,Dock.Top);panel.Children.Add(header);
            var box=new RichTextBox{IsReadOnly=true,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
            panel.Children.Add(box);Grid.SetColumn(panel,column);layout.Children.Add(panel);return box;
        }
        var original=Pane(1,leftTitle);var reviewed=Pane(2,rightTitle);
        list.SelectionChanged+=(_,_)=>{
            int i=list.SelectedIndex;if(i<0)return;
            void ShowText(RichTextBox box,bool final){
                using var stream=new MemoryStream(Encoding.ASCII.GetBytes(rtf(i,final)));
                new TextRange(box.Document.ContentStart,box.Document.ContentEnd).Load(stream,DataFormats.Rtf);
                box.ScrollToHome();
            }
            ShowText(original,false);ShowText(reviewed,true);
            review.IsEnabled=check!=null && canReview?.Invoke(i)!=false;
        };
        Content=layout;list.SelectedIndex=Math.Clamp(selected,0,items.Length-1);
    }
}
