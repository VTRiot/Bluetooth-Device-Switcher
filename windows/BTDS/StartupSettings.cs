using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Btds
{
    internal static class StartupSettings
    {
        internal static void ShowFor(MainWindow owner)
        {
            string folder = Environment.GetFolderPath(Environment.SpecialFolder.Startup,
                Environment.SpecialFolderOption.DoNotVerify);
            string path = string.IsNullOrEmpty(folder) ? null : Path.Combine(folder, "BTDS.lnk");
            using (var dialog = new BtdsDialog(owner, "BTDS の起動設定", new Size(475, 200)))
            {
                var startup = new CheckBox
                {
                    Text = "Windows にサインインしたら BTDS を起動する",
                    AutoSize = true,
                    Checked = path != null && File.Exists(path),
                    ForeColor = dialog.ForeColor,
                    BackColor = dialog.BackColor
                };
                var error = new Label { AutoSize = true, ForeColor = dialog.ForeColor };
                var save = dialog.ActionButton("保存", delegate
                {
                    try
                    {
                        SetRegistration(path, Application.ExecutablePath, startup.Checked);
                        dialog.DialogResult = DialogResult.OK;
                    }
                    catch (Exception failure)
                    {
                        if (!(failure is IOException || failure is UnauthorizedAccessException
                            || failure is COMException || failure is System.Security.SecurityException)) throw;
                        error.Text = "スタートアップの登録を変更できませんでした。";
                    }
                });
                var cancel = dialog.ActionButton("キャンセル");
                cancel.DialogResult = DialogResult.Cancel;
                var layout = BtdsDialog.Stack();
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                layout.Controls.Add(startup, 0, 0);
                layout.Controls.Add(new Label
                {
                    Text = "起動するとタスクトレイで待ち受けます。",
                    AutoSize = true
                }, 0, 1);
                layout.Controls.Add(error, 0, 2);
                layout.Controls.Add(BtdsDialog.Actions(save, cancel), 0, 3);
                dialog.Controls.Add(layout);
                dialog.AcceptButton = save;
                dialog.CancelButton = cancel;
                dialog.ShowDialog(owner);
            }
        }

        internal static void SetRegistration(string path, string executable, bool enabled)
        {
            if (string.IsNullOrEmpty(path)) throw new IOException("Startup folder unavailable.");
            string folder = Path.GetDirectoryName(path);
            if (!enabled)
            {
                if (Directory.Exists(folder)) File.Delete(path);
                return;
            }

            Directory.CreateDirectory(folder);
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type == null) throw new IOException("Windows Script Host is unavailable.");
            object shell = Activator.CreateInstance(type);
            try
            {
                object shortcut = ((dynamic)shell).CreateShortcut(path);
                try
                {
                    dynamic link = shortcut;
                    link.TargetPath = executable;
                    link.Arguments = "--tray";
                    link.WorkingDirectory = Path.GetDirectoryName(executable);
                    link.Save();
                }
                finally { Marshal.FinalReleaseComObject(shortcut); }
            }
            finally { Marshal.FinalReleaseComObject(shell); }
            if (!File.Exists(path)) throw new IOException("Startup shortcut was not created.");
        }
    }
}
