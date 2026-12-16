using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.DigitalVoice
{
    /// <summary>
    /// What every trunking follower shares: the talkgroups wanted, the control channel to go back to, the hang time, and the little state machine "on the control channel / following a call".
    /// The caller does the tuning: it reads <see cref="TakeRetune"/> and calls <see cref="Advance"/> with the elapsed time. Receive only.
    /// </summary>
    public abstract class TrunkerBase
    {
        private double _quiet, _onVoice; private bool _following; private long? _pending;

        public bool Enabled { get; set; }
        /// <summary>Talkgroups to follow; empty means all of them.</summary>
        public HashSet<int> Talkgroups { get; } = new();
        /// <summary>The frequency of the control channel, set by the user (the channel the receiver starts on).</summary>
        public long ControlHz { get; set; }
        /// <summary>Seconds without voice before going back to the control channel.</summary>
        public double HangSeconds { get; set; } = 2.5;
        /// <summary>Longest stay on one voice channel without voice being heard, as a safety net.</summary>
        public double MaxCallSeconds { get; set; } = 180;
        public bool Following => _following;
        public int CurrentTalkgroup { get; private set; } = -1;
        /// <summary>Set by the pipeline: true while another trunker is already following a call, so that only one follows at a time.</summary>
        public Func<bool>? OtherBusy { get; set; }
        /// <summary>A line for the event list when the trunker changes channel.</summary>
        public event Action<string>? Info;

        /// <summary>Is a grant for this group and frequency to be followed now?</summary>
        protected bool CanFollow(int group) => Enabled && !_following && !(OtherBusy?.Invoke() ?? false) && (Talkgroups.Count == 0 || Talkgroups.Contains(group));

        protected void Follow(int group, long hz, string what)
        {
            _following = true; _quiet = 0; _onVoice = 0; CurrentTalkgroup = group; _pending = hz;
            Info?.Invoke($"{what} trunking: following talkgroup {group} on {hz / 1e6:0.0000} MHz");
        }

        /// <summary>Voice was heard on the voice channel.</summary>
        public void OnVoice() { _quiet = 0; }

        /// <summary>Time passes; goes back to the control channel when the call has ended.</summary>
        public void Advance(double seconds)
        {
            if (!_following) return;
            _quiet += seconds; _onVoice += seconds;
            if (_quiet >= HangSeconds || _onVoice >= MaxCallSeconds) ReturnToControl("call ended");
        }

        /// <summary>The frequency to move to, if the trunker wants a move; read once.</summary>
        public long? TakeRetune() { var p = _pending; _pending = null; return p; }

        protected abstract string Label { get; }

        public void ReturnToControl(string why)
        {
            if (!_following) return;
            _following = false; CurrentTalkgroup = -1; _pending = ControlHz;
            Info?.Invoke($"{Label} trunking: back to the control channel ({why})");
        }

        protected void ResetBase() { _following = false; _pending = null; CurrentTalkgroup = -1; _quiet = _onVoice = 0; }
    }
}
