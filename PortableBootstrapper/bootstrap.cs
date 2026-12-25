using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace CleanTB.Portable
{
    internal static class Program
    {
        private const string DotNet8DesktopUrl = "https://aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe";
        private const uint PayloadMagicV1 = 0x31425443u; // "CTB1"
        private const uint PayloadMagicV2 = 0x32425443u; // "CTB2"
        private const uint COMPRESS_ALGORITHM_LZMS = 5;

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [DllImport("cabinet.dll", SetLastError = true)]
        private static extern bool CreateDecompressor(uint Algorithm, IntPtr AllocationRoutines, out IntPtr DecompressorHandle);

        [DllImport("cabinet.dll", SetLastError = true)]
        private static extern bool Decompress(IntPtr DecompressorHandle, byte[] CompressedData, UIntPtr CompressedDataSize, byte[] UncompressedBuffer, UIntPtr UncompressedBufferSize, out UIntPtr UncompressedDataSize);

        [DllImport("cabinet.dll", SetLastError = true)]
        private static extern bool CloseDecompressor(IntPtr DecompressorHandle);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
        private struct TASKDIALOG_BUTTON
        {
            public int nButtonID;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string pszButtonText;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
        private struct TASKDIALOGCONFIG
        {
            public uint cbSize;
            public IntPtr hwndParent;
            public IntPtr hInstance;
            public uint dwFlags;
            public uint dwCommonButtons;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string pszWindowTitle;
            public IntPtr hMainIcon;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string pszMainInstruction;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string pszContent;
            public uint cButtons;
            public IntPtr pButtons;
            public int nDefaultButton;
            public uint cRadioButtons;
            public IntPtr pRadioButtons;
            public int nDefaultRadioButton;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string pszVerificationText;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string pszExpandedInformation;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string pszExpandedControlText;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string pszCollapsedControlText;
            public IntPtr hFooterIcon;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string pszFooter;
            public IntPtr pfCallback;
            public IntPtr lpCallbackData;
            public uint cxWidth;
        }

        [DllImport("comctl32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int TaskDialogIndirect(ref TASKDIALOGCONFIG pTaskConfig, out int pnButton, out int pnRadioButton, out bool pfVerificationFlagChecked);

        [STAThread]
        private static int Main(string[] args)
        {
            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (!IsDotNet8DesktopInstalled())
            {
                if (!PromptAndInstallDotNet8())
                {
                    return 1;
                }
            }

            string extractedExe = ExtractPayloadExe();
            if (string.IsNullOrEmpty(extractedExe) || !File.Exists(extractedExe))
            {
                MessageBox.Show("Failed to initialize CleanTB Portable runtime payload.", "CleanTB Portable", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 2;
            }

            string selfExe = Assembly.GetExecutingAssembly().Location;
            if (string.IsNullOrEmpty(selfExe))
            {
                try { selfExe = Process.GetCurrentProcess().MainModule.FileName; } catch { }
            }
            if (!string.IsNullOrEmpty(selfExe))
            {
                Environment.SetEnvironmentVariable("CLEANTB_LAUNCH_EXE", selfExe);
                try
                {
                    string appDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CleanTB");
                    Directory.CreateDirectory(appDataDir);
                    File.WriteAllText(Path.Combine(appDataDir, "portable_launcher.txt"), selfExe);
                }
                catch { }
            }

            string rawArgs = BuildCommandLineArgs(args);
            string portableArg = !string.IsNullOrEmpty(selfExe) ? "--portable-exe \"" + selfExe + "\"" : string.Empty;
            string combinedArgs = string.IsNullOrEmpty(portableArg)
                ? rawArgs
                : (string.IsNullOrEmpty(rawArgs) ? portableArg : portableArg + " " + rawArgs);

            var psi = new ProcessStartInfo
            {
                FileName = extractedExe,
                Arguments = combinedArgs,
                WorkingDirectory = Path.GetDirectoryName(extractedExe) ?? AppDomain.CurrentDomain.BaseDirectory,
                UseShellExecute = false
            };

            Process.Start(psi);
            return 0;
        }

        private static string BuildCommandLineArgs(string[] args)
        {
            if (args == null || args.Length == 0) return string.Empty;
            string[] quoted = new string[args.Length];
            for (int i = 0; i < args.Length; i++)
            {
                quoted[i] = args[i].IndexOf(' ') >= 0 ? "\"" + args[i].Replace("\"", "\\\"") + "\"" : args[i];
            }
            return string.Join(" ", quoted);
        }

        private static bool DirHasDotNet8Desktop(string baseDir)
        {
            if (string.IsNullOrEmpty(baseDir)) return false;
            try
            {
                string desktopDir = Path.Combine(baseDir, "shared", "Microsoft.WindowsDesktop.App");
                if (!Directory.Exists(desktopDir)) return false;
                foreach (string sub in Directory.GetDirectories(desktopDir, "8.*"))
                {
                    if (File.Exists(Path.Combine(sub, "Microsoft.WindowsDesktop.App.deps.json")))
                    {
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private static bool IsDotNet8DesktopInstalled()
        {
            string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (DirHasDotNet8Desktop(Path.Combine(progFiles, "dotnet"))) return true;

            string dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
            if (!string.IsNullOrEmpty(dotnetRoot) && DirHasDotNet8Desktop(dotnetRoot)) return true;

            try
            {
                using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (var key = hklm.OpenSubKey(@"SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App", false))
                {
                    if (key != null)
                    {
                        foreach (string name in key.GetValueNames())
                        {
                            if (name.StartsWith("8.", StringComparison.OrdinalIgnoreCase))
                            {
                                return true;
                            }
                        }
                    }
                }
            }
            catch { }

            return false;
        }

        private static bool PromptAndInstallDotNet8()
        {
            Icon appIcon = null;
            try { appIcon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location); } catch { }

            bool userAccepted = false;
            try
            {
                var btn = new TASKDIALOG_BUTTON
                {
                    nButtonID = 1001,
                    pszButtonText = "Install .NET 8 && Launch CleanTB\nDownloads Microsoft .NET 8 Desktop Runtime (~56 MB) automatically in one click."
                };
                IntPtr pBtn = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(TASKDIALOG_BUTTON)));
                try
                {
                    Marshal.StructureToPtr(btn, pBtn, false);
                    var cfg = new TASKDIALOGCONFIG
                    {
                        cbSize = (uint)Marshal.SizeOf(typeof(TASKDIALOGCONFIG)),
                        dwFlags = 0x0010 | 0x0008 | 0x0004,
                        dwCommonButtons = 0x0008,
                        hMainIcon = appIcon != null ? appIcon.Handle : IntPtr.Zero,
                        pszWindowTitle = "CleanTB Portable",
                        pszMainInstruction = "Install .NET 8 Desktop Runtime to run CleanTB",
                        pszContent = "CleanTB Portable uses Microsoft .NET 8 Desktop Runtime (x64), which isn't installed on this PC yet.\n\nClick below to download and install it automatically without any extra steps.",
                        cButtons = 1,
                        pButtons = pBtn,
                        nDefaultButton = 1001
                    };
                    int pressed;
                    int radio;
                    bool verified;
                    if (TaskDialogIndirect(ref cfg, out pressed, out radio, out verified) == 0 && pressed == 1001)
                    {
                        userAccepted = true;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(pBtn);
                }
            }
            catch
            {
                var res = MessageBox.Show(
                    "CleanTB Portable needs Microsoft .NET 8 Desktop Runtime (x64, ~56 MB).\n\nClick OK to automatically download and install it now, then launch CleanTB.",
                    "CleanTB Portable",
                    MessageBoxButtons.OKCancel,
                    MessageBoxIcon.Information);
                userAccepted = res == DialogResult.OK;
            }

            if (!userAccepted) return false;

            using (var dlg = new PrereqProgressForm(appIcon))
            {
                dlg.ShowDialog();
                return dlg.Succeeded && IsDotNet8DesktopInstalled();
            }
        }

        private static string ExtractPayloadExe()
        {
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.bin"))
            {
                if (s == null) return string.Empty;

                using (var br = new BinaryReader(s))
                {
                    uint magic = br.ReadUInt32();
                    if (magic != PayloadMagicV1 && magic != PayloadMagicV2) return string.Empty;
                    uint rawLen = br.ReadUInt32();
                    uint tagVal = br.ReadUInt32();
                    uint headerParam = br.ReadUInt32(); // V1: flags, V2: blockCount

                    string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    string rootDir = Path.Combine(localAppData, "CleanTB");
                    string keepName = "portable_" + tagVal.ToString("x8");
                    string targetDir = Path.Combine(rootDir, keepName);
                    Directory.CreateDirectory(targetDir);

                    string targetExe = Path.Combine(targetDir, "CleanTB.exe");
                    bool needsWrite = true;
                    try
                    {
                        if (File.Exists(targetExe) && new FileInfo(targetExe).Length == rawLen)
                        {
                            needsWrite = false;
                        }
                    }
                    catch { }

                    if (needsWrite)
                    {
                        byte[] rawBytes;
                        if (magic == PayloadMagicV2)
                        {
                            rawBytes = new byte[rawLen];
                            int writeOffset = 0;
                            for (uint b = 0; b < headerParam; b++)
                            {
                                uint blockRawLen = br.ReadUInt32();
                                uint blockCompLen = br.ReadUInt32();
                                byte[] compBlock = br.ReadBytes((int)blockCompLen);
                                byte[] outBlock = new byte[blockRawLen];

                                IntPtr hDecomp;
                                if (!CreateDecompressor(COMPRESS_ALGORITHM_LZMS, IntPtr.Zero, out hDecomp))
                                {
                                    throw new InvalidOperationException("CreateDecompressor failed.");
                                }
                                try
                                {
                                    UIntPtr outSize;
                                    if (!Decompress(hDecomp, compBlock, (UIntPtr)compBlock.Length, outBlock, (UIntPtr)blockRawLen, out outSize) ||
                                        (uint)outSize != blockRawLen)
                                    {
                                        throw new InvalidOperationException("LZMS block decompression failed.");
                                    }
                                }
                                finally
                                {
                                    CloseDecompressor(hDecomp);
                                }

                                Buffer.BlockCopy(outBlock, 0, rawBytes, writeOffset, (int)blockRawLen);
                                writeOffset += (int)blockRawLen;
                            }
                        }
                        else
                        {
                            int compLen = (int)(s.Length - 16);
                            byte[] compBytes = br.ReadBytes(compLen);

                            if (headerParam == 1)
                            {
                                rawBytes = new byte[rawLen];
                                IntPtr hDecomp;
                                if (!CreateDecompressor(COMPRESS_ALGORITHM_LZMS, IntPtr.Zero, out hDecomp))
                                {
                                    throw new InvalidOperationException("CreateDecompressor failed.");
                                }
                                try
                                {
                                    UIntPtr outSize;
                                    if (!Decompress(hDecomp, compBytes, (UIntPtr)compBytes.Length, rawBytes, (UIntPtr)rawLen, out outSize) ||
                                        (uint)outSize != rawLen)
                                    {
                                        throw new InvalidOperationException("LZMS decompression failed.");
                                    }
                                }
                                finally
                                {
                                    CloseDecompressor(hDecomp);
                                }
                            }
                            else
                            {
                                rawBytes = compBytes;
                            }
                        }

                        File.WriteAllBytes(targetExe, rawBytes);

                        try
                        {
                            foreach (string dir in Directory.GetDirectories(rootDir, "portable_*"))
                            {
                                if (!string.Equals(Path.GetFileName(dir), keepName, StringComparison.OrdinalIgnoreCase))
                                {
                                    try { Directory.Delete(dir, true); } catch { }
                                }
                            }
                        }
                        catch { }
                    }

                    return targetExe;
                }
            }
        }

        private sealed class PrereqProgressForm : Form
        {
            private readonly Label _lblStatus;
            private readonly ProgressBar _bar;
            private readonly Button _btnCancel;
            private WebClient _client;
            private bool _cancelled;
            public bool Succeeded { get; private set; }

            public PrereqProgressForm(Icon icon)
            {
                Text = "CleanTB Setup";
                ClientSize = new Size(420, 118);
                FormBorderStyle = FormBorderStyle.FixedDialog;
                StartPosition = FormStartPosition.CenterScreen;
                MaximizeBox = false;
                MinimizeBox = false;
                TopMost = true;
                if (icon != null) Icon = icon;
                Font = new Font("Segoe UI", 9f);

                _lblStatus = new Label
                {
                    Text = "Connecting to Microsoft CDN...",
                    Location = new Point(16, 16),
                    Size = new Size(388, 22)
                };

                _bar = new ProgressBar
                {
                    Location = new Point(16, 44),
                    Size = new Size(388, 22),
                    Minimum = 0,
                    Maximum = 100
                };

                _btnCancel = new Button
                {
                    Text = "Cancel",
                    Location = new Point(314, 78),
                    Size = new Size(90, 28)
                };
                _btnCancel.Click += (s, e) =>
                {
                    _cancelled = true;
                    _btnCancel.Enabled = false;
                    _lblStatus.Text = "Cancelling...";
                    if (_client != null) { try { _client.CancelAsync(); } catch { } }
                };

                Controls.Add(_lblStatus);
                Controls.Add(_bar);
                Controls.Add(_btnCancel);

                Shown += async (s, e) => await RunDownloadAndInstallAsync();
            }

            private async Task RunDownloadAndInstallAsync()
            {
                string tempExe = Path.Combine(Path.GetTempPath(), "cleantb_dotnet8_desktop_x64.exe");
                try
                {
                    ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | (SecurityProtocolType)12288;
                    if (File.Exists(tempExe)) { try { File.Delete(tempExe); } catch { } }

                    _client = new WebClient();
                    _client.DownloadProgressChanged += (s, ev) =>
                    {
                        if (IsDisposed) return;
                        _bar.Value = Math.Min(100, Math.Max(0, ev.ProgressPercentage));
                        double gotMb = ev.BytesReceived / (1024.0 * 1024.0);
                        double totMb = ev.TotalBytesToReceive > 0 ? ev.TotalBytesToReceive / (1024.0 * 1024.0) : 55.7;
                        _lblStatus.Text = string.Format("Downloading .NET 8 Desktop Runtime... {0}% ({1:F1} / {2:F1} MB)", ev.ProgressPercentage, gotMb, totMb);
                    };

                    await _client.DownloadFileTaskAsync(new Uri(DotNet8DesktopUrl), tempExe);
                    if (_cancelled) { Close(); return; }

                    _btnCancel.Enabled = false;
                    _bar.Style = ProgressBarStyle.Marquee;
                    _bar.MarqueeAnimationSpeed = 30;
                    _lblStatus.Text = "Installing .NET 8 Desktop Runtime (approve UAC if prompted)...";

                    int exitCode = await Task.Run(() =>
                    {
                        using (var p = Process.Start(new ProcessStartInfo
                        {
                            FileName = tempExe,
                            Arguments = "/install /quiet /norestart",
                            UseShellExecute = true
                        }))
                        {
                            if (p == null) return -1;
                            p.WaitForExit();
                            return p.ExitCode;
                        }
                    });

                    if (exitCode == 0 || exitCode == 3010 || exitCode == 1638 || IsDotNet8DesktopInstalled())
                    {
                        Succeeded = true;
                    }
                    else
                    {
                        MessageBox.Show(this, string.Format(".NET 8 setup exited with code {0}.", exitCode), "CleanTB Portable", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }
                catch (WebException wex)
                {
                    if (!_cancelled && wex.Status != WebExceptionStatus.RequestCanceled)
                    {
                        MessageBox.Show(this, "Could not download .NET 8 Desktop Runtime:\n" + wex.Message, "CleanTB Portable", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    MessageBox.Show(this, "Administrator permission is required to install .NET 8 Desktop Runtime.", "CleanTB Portable", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                catch (Exception ex)
                {
                    if (!_cancelled)
                    {
                        MessageBox.Show(this, "Could not install .NET 8 Desktop Runtime:\n" + ex.Message, "CleanTB Portable", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }
                finally
                {
                    if (_client != null) _client.Dispose();
                    if (File.Exists(tempExe)) { try { File.Delete(tempExe); } catch { } }
                    if (!IsDisposed) Close();
                }
            }
        }
    }
}
