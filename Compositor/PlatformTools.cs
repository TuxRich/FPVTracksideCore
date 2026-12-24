using Composition.Layers;
using Composition.Nodes;
using Composition.Text;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Tools;

namespace Composition
{
    public enum PlatformFeature
    {
        Speech,
        Video,
        Windows,
        GMFBridge,
        SecondaryWindow,
        Training
    }

    public abstract class PlatformTools
    {

        public abstract ITextRenderer CreateTextRenderer();

        public abstract ISpeaker CreateSpeaker(string voice);
        public IEnumerable<string> GetSpeakerVoices()
        {
            using (ISpeaker speaker = CreateSpeaker(null))
            {
                return speaker.GetVoices();
            }
        }

        public abstract DirectoryInfo WorkingDirectory { get; }

        public abstract IClipboard Clipboard { get; }

        public abstract bool ThreadedDrawing { get; }

        public abstract void ShowNewWindow(Node node);

        public abstract string OpenFileDialog(string title, string fileExtension);
        public abstract string SaveFileDialog(string title, string fileExtension);
        public abstract void Invoke(Action value);

        public abstract void OpenFileManager(string directory);

        // Null if it can't be told on this platform.
        public virtual IGraphicsDeviceWatch WatchGraphicsDevice(Microsoft.Xna.Framework.Graphics.GraphicsDevice graphicsDevice)
        {
            return null;
        }

        // Starts another copy of the app. False if it can't be.
        public virtual bool StartAgain(string[] arguments)
        {
            return false;
        }

        // A message from the system rather than drawn by the app, for when that no longer works. Waits for it to be closed.
        public virtual void ShowSystemMessage(string message)
        {
        }

        public PlatformFeature[] Features { get; protected set; }
        public abstract string InstallerExtension { get; }

        public bool HasFeature(PlatformFeature platformFeature)
        {
            return Features.Contains(platformFeature);
        }

        public virtual bool Check(string toCheck)
        {
            return false;
        }

        public abstract Keys[] CutCopyPasteModifierKeys { get; }

        public Game Game { get; private set; }

        public virtual bool Focused => Game == null ? true : Game.IsActive;

        public void SetGame(Game game)
        {
            Game = game;
        }

        public void AddFeature(PlatformFeature feature)
        {
            Features = Features.Append(feature).ToArray();
        }
    }

    public interface IGraphicsDeviceWatch : IDisposable
    {
        // Why the graphics device no longer works, or null if it does. Can be called from any thread.
        string GetProblem();

        // How much of the graphics card's memory the app's using, and how much Windows lets it have, in bytes.
        void GetMemory(out long used, out long allowed);
    }

    public class LoginDetails
    {
        public string AuthKey { get; set; }

        public string MultiGPKey { get; set; }

        public LoginDetails()
        {
            AuthKey = "";
            MultiGPKey = "";
        }
    }

}
