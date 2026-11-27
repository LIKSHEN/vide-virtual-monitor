using System;
using System.Drawing;
using System.Windows.Forms;

namespace Vide
{
    /// <summary>Asks for a width x height to add to the virtual monitor's resolution list.</summary>
    internal sealed class CustomResolutionDialog : Form
    {
        readonly NumericUpDown width = new NumericUpDown();
        readonly NumericUpDown height = new NumericUpDown();

        CustomResolutionDialog()
        {
            Text = "Custom resolution";
            Icon = MainForm.AppIcon;
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Segoe UI", 9f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;

            foreach (var n in new[] { width, height })
            {
                n.Width = 80;
                n.Increment = 8;
                n.TextAlign = HorizontalAlignment.Right;
            }
            width.Minimum = 640; width.Maximum = 7680; width.Value = 1920;
            height.Minimum = 480; height.Maximum = 4320; height.Value = 1080;

            var ok = new Button { Text = "Add", DialogResult = DialogResult.OK, AutoSize = true };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
            AcceptButton = ok;
            CancelButton = cancel;

            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 6, 0, 6) };
            row.Controls.Add(width);
            row.Controls.Add(new Label { Text = "x", AutoSize = true, Margin = new Padding(4, 6, 4, 0) });
            row.Controls.Add(height);
            row.Controls.Add(new Label { Text = "pixels, 60 Hz", AutoSize = true, Margin = new Padding(6, 6, 0, 0), ForeColor = Color.DimGray });

            var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill };
            buttons.Controls.Add(cancel);
            buttons.Controls.Add(ok);

            var root = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Padding = new Padding(12) };
            root.Controls.Add(new Label
            {
                Text = "Width x height for the virtual monitor (640x480 up to 7680x4320).\r\n" +
                       "Very large sizes make sharing and the preview heavier.",
                AutoSize = true
            });
            root.Controls.Add(row);
            root.Controls.Add(buttons);
            Controls.Add(root);
        }

        public static bool Ask(IWin32Window owner, out Resolution result)
        {
            using (var dlg = new CustomResolutionDialog())
            {
                result = new Resolution();
                if (dlg.ShowDialog(owner) != DialogResult.OK) return false;
                result = new Resolution((int)dlg.width.Value, (int)dlg.height.Value);
                return true;
            }
        }
    }
}
