using System;
using System.Linq;
using System.Windows.Forms;

namespace Hopper.CanvasInput
{
    internal sealed partial class CanvasShortcutHook
    {
        private static readonly int DrawingActive = Environment.OSVersion.Platform == PlatformID.Win32NT
            ? RegisterWindowMessage("Hopper.Grasshopper.CanvasShortcut.DrawingActive.v1") : 0;

        // HopperDraw tools can stay active between Grasshopper interactions, and
        // it answers 1 for them. Without it, or with a version that predates the
        // query, the window returns 0.
        private bool PeerIsDrawing() => DrawingActive != 0
            && SendMessage(Handle, DrawingActive, IntPtr.Zero, IntPtr.Zero) == new IntPtr(1);

        private void ObserveKey(Keys key, int message)
        {
            // A key claimed by HopperDraw carries a flag in message, so it is
            // out of scope and resets a pending tap.
            var inScope = ObservedKeyInScope(message);
            foreach (var registration in _registrations.ToArray())
            {
                if (inScope && CanOwn(registration, key)) continue;
                if (_pressedOwner == registration) _pressedOwner = null;
                registration.Reset();
            }
        }

        private Registration FindOwner(Keys key) =>
            _registrations.FirstOrDefault(registration => CanOwn(registration, key));

        // Ask the peer before eligibility, which can show a hint.
        private bool CanOwn(Registration registration, Keys key) =>
            key == registration.Key && !PeerIsDrawing() && registration.Eligible(key);

        private void ResetForKeyUp(Keys key)
        {
            foreach (var registration in _registrations.ToArray())
                if (key != registration.Key) registration.Reset();
        }
    }
}
