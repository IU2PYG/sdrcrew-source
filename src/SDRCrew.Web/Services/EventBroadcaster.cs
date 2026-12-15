using System;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;

namespace SDRCrew.Web.Services
{
    // Fan-out hub for Server-Sent Events: each connected browser tab gets its own bounded
    // channel; Publish() writes a JSON-encoded "event: type / data: payload" frame to all of
    // them. Event names are "<module>.<kind>" (e.g. "adsb.aircraft", "spectrum.row") so the
    // single /api/stream connection can carry every module and the frontend just filters by
    // prefix for whichever panel is open.
    public class EventBroadcaster
    {
        private readonly ConcurrentDictionary<Guid, Channel<string>> _subscribers = new();

        public (Guid Id, ChannelReader<string> Reader) Subscribe()
        {
            var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(500)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
            });
            var id = Guid.NewGuid();
            _subscribers[id] = channel;
            return (id, channel.Reader);
        }

        public void Unsubscribe(Guid id)
        {
            if (_subscribers.TryRemove(id, out var channel))
                channel.Writer.TryComplete();
        }

        public void Publish(string eventType, object payload)
        {
            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            });
            var frame = $"event: {eventType}\ndata: {json}\n\n";
            foreach (var kv in _subscribers)
            {
                kv.Value.Writer.TryWrite(frame);
            }
        }
    }
}
