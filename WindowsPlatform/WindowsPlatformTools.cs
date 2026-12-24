using Composition;
using Composition.Nodes;
using Composition.Text;
using ImageServer;
using Microsoft.VisualBasic.Logging;
using Microsoft.Xna.Framework;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Tools;
using UI;
using UI.Video;

namespace WindowsPlatform
{
    public class WindowsPlatformTools : PlatformTools
    {

        private IClipboard clipboard;
        public override IClipboard Clipboard { get => clipboard; }
       
        public Control Control { get; private set; }

        public const string loginFile = @"data\login.enc";

        public override string InstallerExtension
        {
            get
            {
                return ".msi";
            }
        }

        private DirectoryInfo workingDirectory;
        public override DirectoryInfo WorkingDirectory
        {
            get
            {
                return workingDirectory;
            }
        }

        public override bool ThreadedDrawing { get { return true; } }

        public override Microsoft.Xna.Framework.Input.Keys[] CutCopyPasteModifierKeys => [Microsoft.Xna.Framework.Input.Keys.LeftControl, Microsoft.Xna.Framework.Input.Keys.RightControl];

        public WindowsPlatformTools()
        {
            workingDirectory = new DirectoryInfo(Directory.GetCurrentDirectory());
            clipboard = new Clipboard();

            Features = new PlatformFeature[]
            {
                PlatformFeature.Speech,
                PlatformFeature.Video,
                PlatformFeature.GMFBridge,
                PlatformFeature.SecondaryWindow
            };
        }

        public override ITextRenderer CreateTextRenderer()
        {
            if (ApplicationProfileSettings.Instance.TextRenderer == ApplicationProfileSettings.TextRendererBackend.Skia)
            {
                return new TextRenderSkia();
            }

            return new TextRenderWPF();
        }

        public override void ShowNewWindow(Node node)
        {
            Action d = () =>
            {
                CompositionLayerForm.ShowNewWindow(Control, node);
            };

            Control.BeginInvoke(d);
        }

        public virtual void SetGameWindow(GameWindow window, System.Drawing.Icon icon)
        {
            Control = System.Windows.Forms.Control.FromHandle(window.Handle);

            Form form = Control as Form;
            if (form != null)
            {
                form.Icon = icon;
            }
        }

        public override string OpenFileDialog(string title, string filter)
        {
            string output = null;
            RunAsSTAThread(() =>
            {
                System.Windows.Forms.OpenFileDialog openDialog = new System.Windows.Forms.OpenFileDialog();
                openDialog.Filter = filter;
                openDialog.Title = title;
                if (openDialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                {
                    output = openDialog.FileName;
                }
            });

            return output;
        }

        public override string SaveFileDialog(string title, string filter)
        {
            string output = null;
            RunAsSTAThread(() =>
            {
                System.Windows.Forms.SaveFileDialog saveDialog = new System.Windows.Forms.SaveFileDialog();
                saveDialog.Filter = filter;
                saveDialog.Title = title;
                if (saveDialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                {
                    output = saveDialog.FileName;
                }
            });

            return output;
        }

        public override IGraphicsDeviceWatch WatchGraphicsDevice(Microsoft.Xna.Framework.Graphics.GraphicsDevice graphicsDevice)
        {
            return new Direct3DDeviceWatch((SharpDX.Direct3D11.Device)graphicsDevice.Handle);
        }

        public override bool StartAgain(string[] arguments)
        {
            System.Diagnostics.ProcessStartInfo startInfo = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath);
            startInfo.WorkingDirectory = WorkingDirectory.FullName;
            foreach (string argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            using (System.Diagnostics.Process process = System.Diagnostics.Process.Start(startInfo))
            {
                return process != null;
            }
        }

        public override void ShowSystemMessage(string message)
        {
            MessageBox.Show(message, "FPVTrackside", MessageBoxButtons.OK, MessageBoxIcon.Error, MessageBoxDefaultButton.Button1, MessageBoxOptions.DefaultDesktopOnly);
        }

        public override void Invoke(Action value)
        {
            Control.BeginInvoke(value);
        }

        public override ISpeaker CreateSpeaker(string voice)
        {
            try
            {
                ISpeaker speaker = new WindowsSpeaker();
                if (voice != null)
                {
                    speaker.SelectVoice(voice);
                }
                return speaker;
            }
            catch (Exception e)
            {
                Logger.SoundLog.LogException(this, e);
                return null;
            }
        }

        public static void RunAsSTAThread(Action action)
        {
            AutoResetEvent autoreset = new AutoResetEvent(false);
            Thread thread = new Thread(() =>
                {
                    // An exception on this thread would crash the app, and leave the caller waiting.
                    try
                    {
                        action();
                    }
                    catch (Exception e)
                    {
                        Logger.UI.LogException(e);
                    }
                    autoreset.Set();
                });
            thread.Name = "STA Hack";
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            autoreset.WaitOne();
            thread.Join();
        }


        public delegate T ActionT<T>();
        public static bool ReturnAsSTAThread<T>(ActionT<T> action, out T output)
        {
            T t = default(T);

            AutoResetEvent autoreset = new AutoResetEvent(false);
            Thread thread = new Thread(() =>
                {
                    // As in RunAsSTAThread.
                    try
                    {
                        t = action();
                    }
                    catch (Exception e)
                    {
                        Logger.UI.LogException(e);
                    }
                    autoreset.Set();
                });
            thread.Name = "STA Hack";
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            autoreset.WaitOne();
            thread.Join();

            output = t;
            return true;
        }

        public override void OpenFileManager(string directory)
        {
            FileInfo file = new FileInfo(directory);
            if (file.Exists)
            {
                directory = file.DirectoryName;
            }
            System.Diagnostics.Process.Start("explorer.exe", directory);
        }
    }

    public class Direct3DDeviceWatch : IGraphicsDeviceWatch
    {
        private SharpDX.Direct3D11.Device device;

        public Direct3DDeviceWatch(SharpDX.Direct3D11.Device device)
        {
            // A reference of its own, so it's still there to ask if MonoGame has let go of it.
            this.device = device.QueryInterface<SharpDX.Direct3D11.Device>();
        }

        public string GetProblem()
        {
            SharpDX.Result reason = device.DeviceRemovedReason;
            return reason.Failure ? reason.ToString() : null;
        }

        public void GetMemory(out long used, out long allowed)
        {
            using (SharpDX.DXGI.Device dxgiDevice = device.QueryInterface<SharpDX.DXGI.Device>())
            using (SharpDX.DXGI.Adapter adapter = dxgiDevice.Adapter)
            using (SharpDX.DXGI.Adapter3 adapter3 = adapter.QueryInterface<SharpDX.DXGI.Adapter3>())
            {
                SharpDX.DXGI.QueryVideoMemoryInformation memory = adapter3.QueryVideoMemoryInfo(0, SharpDX.DXGI.MemorySegmentGroup.Local);
                used = memory.CurrentUsage;
                allowed = memory.Budget;
            }
        }

        public void Dispose()
        {
            device?.Dispose();
            device = null;
        }
    }

    public class WindowsPlatformToolsGDI : WindowsPlatformTools
    {

        private bool focused;
        public override bool Focused { get => focused; }

        public override void SetGameWindow(GameWindow window, Icon icon)
        {
            base.SetGameWindow(window, icon);

            if (Control != null)
            {
                Control.GotFocus += (e, s) => { focused = true; };
                Control.LostFocus += (e, s) => { focused = false; };
                focused = Control.Focused;
            }
            else
            {
                throw new Exception("Windows forms was expected");
            }
        }
    }

}
