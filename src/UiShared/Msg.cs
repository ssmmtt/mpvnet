
using System;
using System.Threading;
using System.Windows;

using WinForms = System.Windows.Forms;

using MsgBoxEx;

public class Msg
{
    public static void ShowInfo(object msg) => Show(msg, MessageBoxImage.Information);

    public static void ShowError(object msg) => Show(msg, MessageBoxImage.Error);

    public static void ShowWarning(object msg) => Show(msg, MessageBoxImage.Warning);

    public static MessageBoxResult ShowQuestion(object msg,
        MessageBoxButton buttons = MessageBoxButton.OKCancel)
    {
        return Show(msg, MessageBoxImage.Question, buttons);
    }

    public static void ShowException(Exception exception)
    {
        if (exception == null)
            return;

        Show(exception.Message, MessageBoxImage.Error, MessageBoxButton.OK, exception.ToString());
    }

    public static MessageBoxResult Show(
        object msg,
        MessageBoxImage img,
        MessageBoxButton buttons = MessageBoxButton.OK,
        string details = null)
    {
        string text = (msg ?? "").ToString().Trim();

        MessageBoxResult fn()
        {
            MessageBoxEx.DetailsText = details;
            return MessageBoxEx.OpenMessageBox(text,
                WinForms.Application.ProductName, buttons, img);
        }

        if (Application.Current == null)
        {
            WinForms.MessageBoxIcon icon = WinForms.MessageBoxIcon.Information;
            if (img == MessageBoxImage.Error) icon = WinForms.MessageBoxIcon.Error;
            else if (img == MessageBoxImage.Warning) icon = WinForms.MessageBoxIcon.Warning;
            else if (img == MessageBoxImage.Question) icon = WinForms.MessageBoxIcon.Question;

            WinForms.MessageBoxButtons wfButtons = WinForms.MessageBoxButtons.OK;
            if (buttons == MessageBoxButton.OKCancel) wfButtons = WinForms.MessageBoxButtons.OKCancel;
            else if (buttons == MessageBoxButton.YesNo) wfButtons = WinForms.MessageBoxButtons.YesNo;
            else if (buttons == MessageBoxButton.YesNoCancel) wfButtons = WinForms.MessageBoxButtons.YesNoCancel;

            string full = string.IsNullOrEmpty(details) ? text : text + "\n\n" + details;
            WinForms.DialogResult dr = WinForms.MessageBox.Show(full, WinForms.Application.ProductName, wfButtons, icon);
            switch (dr)
            {
                case WinForms.DialogResult.OK: return MessageBoxResult.OK;
                case WinForms.DialogResult.Cancel: return MessageBoxResult.Cancel;
                case WinForms.DialogResult.Yes: return MessageBoxResult.Yes;
                case WinForms.DialogResult.No: return MessageBoxResult.No;
                default: return MessageBoxResult.None;
            }
        }

        ApartmentState state = Thread.CurrentThread.GetApartmentState();
       
        if (state == ApartmentState.STA)
            return fn();
        else
            return Application.Current.Dispatcher.Invoke(fn);
    }
}
