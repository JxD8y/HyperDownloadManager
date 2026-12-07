using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using HyperDownloadManager.Dialogs.MessageBoxDialog;

namespace HyperDownloadManager.Dialogs
{
    public class DialogViewModel
    {
        public string? Title { get; set; }
        public DialogMode DialogMode { get; set; } = DialogMode.InApp;
        public Page? DialogContent { get; set; }
        public float? DialogHeight { get; set; }
        public float? DialogWidth { get; set; }
        public bool? OnTopDialog { get; set; }
        public DialogBox? Dialog { get; set; }
        public MessageBoxStatus messageBoxStatus { get; set; } = MessageBoxStatus.NONE;

        public DialogViewModel() { }

        public DialogViewModel(string title, Page dialogContent)
        {
            Title = title;
            DialogContent = dialogContent;
        }

        public DialogViewModel(Page dialogContent, DialogMode dm)
        {
            Title = "";
            DialogContent = dialogContent;
            DialogMode = dm;
        }

        public DialogViewModel(string title, Page dialogContent, float dialogHeight, float dialogWidth, bool onTopDialog)
        {
            Title = title;
            DialogContent = dialogContent;
            DialogHeight = dialogHeight;
            DialogWidth = dialogWidth;
            OnTopDialog = onTopDialog;
        }

        public async Task<MessageBoxStatus?> Show()
        {
            if (DialogContent != null)
            {
                if (DialogMode == DialogMode.Window)
                {
                    GlobalSupervisor.MainWindow?.Dispatcher.Invoke(() =>
                    {
                        if (string.IsNullOrEmpty(Title))
                            Title = "Message";
                        DialogBox dbx = new DialogBox(Title);
                        if (!double.IsInfinity(DialogContent.MaxWidth) && !double.IsNaN(DialogContent.MaxWidth))
                            dbx.MaxWidth = DialogContent.MaxWidth + 24;
                        if (!double.IsInfinity(DialogContent.MaxHeight) && !double.IsNaN(DialogContent.MaxHeight))
                            dbx.MaxHeight = DialogContent.MaxHeight + 48;
                        dbx.SizeToContent = SizeToContent.WidthAndHeight;
                        dbx.Title = this.Title;
                        this.Dialog = dbx;
                        dbx.Mainframe.Content = DialogContent;
                        dbx.ShowDialog();
                    });
                }
                else
                {
                    GlobalSupervisor.MainWindow?.Dispatcher.Invoke(() =>
                    {
                        GlobalSupervisor.MainWindow.ShowDialog(DialogContent);
                    });
                    while (this.messageBoxStatus == MessageBoxStatus.NONE)
                    {
                        await Task.Delay(250);
                    }
                }
            }

            return this.messageBoxStatus;
        }

        public void Close(MessageBoxStatus state = MessageBoxStatus.OK)
        {
            this.messageBoxStatus = state;
            if (DialogMode == DialogMode.Window)
            {
                this.Dialog?.Close();
            }
            else
            {
                GlobalSupervisor.MainWindow?.CloseDialog();
            }
        }
    }
}
