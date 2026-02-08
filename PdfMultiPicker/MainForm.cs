using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using IOPath = System.IO.Path;

namespace PdfMultiPicker
{
    public class MainForm : Form
    {
        private readonly TextBox txtInput;
        private readonly Button btnBrowse;
        private readonly Button btnProcess;
        private readonly CheckBox chkDebug;
        private readonly Label lblStatus;
        private readonly ProgressBar progress;

        public MainForm()
        {
            Text = "PDF Multi-SKU / Multi-QTY Filter (keeps original layout)";
            Width = 820;
            Height = 210;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;

            txtInput = new TextBox { Left = 12, Top = 16, Width = 640, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            btnBrowse = new Button { Left = 660, Top = 14, Width = 130, Text = "Browse..." };

            btnProcess = new Button { Left = 12, Top = 52, Width = 130, Text = "Process" };
            chkDebug = new CheckBox { Left = 160, Top = 56, Width = 260, Text = "Generate debug PDF + log" };

            lblStatus = new Label { Left = 12, Top = 86, Width = 780, Text = "Select a PDF to begin." };
            progress = new ProgressBar { Left = 12, Top = 120, Width = 778, Height = 18 };

            btnBrowse.Click += (_, __) => BrowsePdf();
            btnProcess.Click += async (_, __) => await ProcessAsync();

            Controls.Add(txtInput);
            Controls.Add(btnBrowse);
            Controls.Add(btnProcess);
            Controls.Add(chkDebug);
            Controls.Add(lblStatus);
            Controls.Add(progress);
        }

        private void BrowsePdf()
        {
            using var ofd = new OpenFileDialog
            {
                Filter = "PDF files (*.pdf)|*.pdf",
                Title = "Select input PDF"
            };

            if (ofd.ShowDialog(this) == DialogResult.OK)
            {
                txtInput.Text = ofd.FileName;
                lblStatus.Text = "Ready.";
                progress.Value = 0;
            }
        }

        private async Task ProcessAsync()
        {
            var inputPath = txtInput.Text?.Trim();
            if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
            {
                MessageBox.Show(this, "Please select a valid PDF file.", "Invalid input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            btnProcess.Enabled = false;
            btnBrowse.Enabled = false;

            try
            {
                var inputDir = Path.GetDirectoryName(inputPath)!;
                var baseName = Path.GetFileNameWithoutExtension(inputPath);

                var outputPath = Path.Combine(inputDir, $"multiple-{baseName}.pdf");
                string? debugPdf = Path.Combine(inputDir, $"debug-{baseName}.pdf"); // chkDebug.Checked ? Path.Combine(dir, $"debug-{baseName}.pdf") : null;
                string? debugLog = Path.Combine(inputDir, $"debug-{baseName}.log.txt");

                lblStatus.Text = "Processing...";
                progress.Value = 0;

                var result = await Task.Run(() =>
                {
                    return PdfProcessor.FilterBlocksKeepOriginalLayoutDebug(
                        inputPath,
                        outputPath,
                        debugPdf,
                        debugLog,
                        onProgress: (current, total) =>
                        {
                            BeginInvoke(new Action(() =>
                            {
                                progress.Maximum = Math.Max(1, total);
                                progress.Value = Math.Min(total, Math.Max(0, current));
                                lblStatus.Text = $"Scanning page {current}/{total}...";
                            }));
                        });
                });

                lblStatus.Text = $"Done. Kept {result.BlocksKept}/{result.BlocksFound} blocks. Output: {outputPath}";
                var details = $@"Completed.

Scanned {result.PdfPagesScanned} pages.
Found {result.BlocksFound} blocks.
Kept {result.BlocksKept} blocks.

Output:
{outputPath}";

                if (chkDebug.Checked)
                {
                    details += $@"

Debug PDF:
{debugPdf}
Debug Log:
{debugLog}";
                }

                MessageBox.Show(this,
                    details,
                    "Success",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                lblStatus.Text = "Error.";
                MessageBox.Show(this, ex.ToString(), "Processing error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                btnProcess.Enabled = true;
                btnBrowse.Enabled = true;
            }
        }
    }
}
