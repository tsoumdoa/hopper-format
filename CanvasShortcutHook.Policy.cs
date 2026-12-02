using System.Linq;
using System.Windows.Forms;

namespace Hopper.CanvasInput
{
    internal sealed partial class CanvasShortcutHook
    {
        private void ObserveKey(Keys key, int message)
        {
            var inScope = ObservedKeyInScope(message);
            foreach (var registration in _registrations.ToArray())
            {
                if (inScope && key == registration.Key && registration.Eligible(key)) continue;
                if (_pressedOwner == registration) _pressedOwner = null;
                registration.Reset();
            }
        }

        private Registration FindOwner(Keys key) =>
            _registrations.FirstOrDefault(registration => registration.Key == key && registration.Eligible(key));

        private void ResetForKeyUp(Keys key)
        {
            foreach (var registration in _registrations.ToArray())
                if (key != registration.Key) registration.Reset();
        }
    }
}
