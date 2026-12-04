
using System;

using static mpvnet.Global;

namespace mpvnet
{
    /// <summary>Hold-to-speed state machine; UI wires key events only.</summary>
    public sealed class HoldSpeedController
    {
        bool _pressed;
        bool _repeated;
        double _original = 1;

        public bool IsPressed => _pressed;
        public bool IsBoosting => _repeated;

        public void OnKeyDown(bool isRepeat)
        {
            if (!isRepeat || !_pressed)
            {
                _pressed = true;
                _repeated = false;
                double current = Core.GetPropertyDouble("speed");
                _original = current > 0 ? current : 1;
                App.SpeedBeforeBoost = _original;
                return;
            }

            if (!_repeated)
            {
                _repeated = true;
                App.SpeedBoosting = true;
                Core.SetPropertyDouble("speed", App.HoldSpeedRight);
            }

            Commands.ShowSpeedOsd();
        }

        public void OnKeyUp()
        {
            if (!_pressed)
                return;

            _pressed = false;

            if (_repeated)
            {
                Core.SetPropertyDouble("speed", _original);
                App.SpeedBoosting = false;
                _repeated = false;
                Commands.ShowSpeedOsd();
                return;
            }

            if (string.Equals(App.HoldSpeedKey, "RIGHT", StringComparison.OrdinalIgnoreCase))
                Core.Command("osd-msg-bar seek 5");
            else if (!string.IsNullOrWhiteSpace(App.HoldSpeedKey))
                Core.CommandV("keypress", App.HoldSpeedKey);
        }

        public void Reset()
        {
            if (_repeated)
            {
                Core.SetPropertyDouble("speed", _original);
                App.SpeedBoosting = false;
                _repeated = false;
                Commands.ShowSpeedOsd();
            }

            _pressed = false;
        }
    }
}
