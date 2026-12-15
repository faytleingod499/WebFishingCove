using System;
using System.Collections.Generic;
using Cove.Server.Actor;

namespace Cove.Server.Plugins
{
    /// <summary>
    /// Lets one plugin ask another to do something without knowing about it: the plugin that can do it registers a handler
    /// under a name, the other one sends a signal by that name. Used by the Feed shop to start a Map Themes fireworks show.
    /// A handler returns true when it did the thing; Send returns false when nobody handles the name (the plugin is not
    /// loaded) or the handler said no, so the caller can undo a purchase.
    /// </summary>
    public static class PluginSignals
    {
        private static readonly object signalLock = new();
        private static readonly Dictionary<string, Func<WFPlayer?, string, bool>> handlers = new();

        /// <summary>Handles signals named <paramref name="name"/> (replaces an earlier handler, e.g. after a plugin reload).</summary>
        public static void Handle(string name, Func<WFPlayer?, string, bool> handler)
        {
            lock (signalLock)
                handlers[name.ToLowerInvariant()] = handler;
        }

        /// <summary>Stops handling <paramref name="name"/> (call it in the plugin's onEnd).</summary>
        public static void Remove(string name)
        {
            lock (signalLock)
                handlers.Remove(name.ToLowerInvariant());
        }

        public static bool Has(string name)
        {
            lock (signalLock)
                return handlers.ContainsKey(name.ToLowerInvariant());
        }

        /// <summary>Sends a signal; true when a handler took it and said yes.</summary>
        public static bool Send(string name, WFPlayer? player, string argument = "")
        {
            Func<WFPlayer?, string, bool>? handler;
            lock (signalLock)
                handlers.TryGetValue(name.ToLowerInvariant(), out handler);
            if (handler == null)
                return false;
            return handler(player, argument ?? "");
        }
    }
}
