using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Cove.Server.Actor;

namespace Cove.Server
{
    public partial class CoveServer
    {
        // !prev [time]: the players who left lately, newest first. The list lives in memory (PreviousPlayers), so after
        // a server restart it starts empty again.
        private const int PrevDefaultMinutes = 10;
        private const int PrevMaxMinutes = 12 * 60;
        private const int PrevMaxShown = 60;
        private const int PrevChunkChars = 440; // under the 480 characters messagePlayer cuts at, so no line is split in two

        private static readonly Regex PrevTimePattern = new(@"^(\d{1,4})\s*([mh]?)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>No argument = 10 minutes. 30m, 2h, 12h or a plain number of minutes; "all" = the longest window. False if it can't be read.</summary>
        private static bool TryReadPrevWindow(string[] args, out int minutes)
        {
            minutes = PrevDefaultMinutes;
            if (args.Length == 0)
                return true;
            if (args.Length > 1)
                return false;

            string word = args[0].Trim();
            if (word.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                minutes = PrevMaxMinutes;
                return true;
            }

            Match m = PrevTimePattern.Match(word);
            if (!m.Success || !int.TryParse(m.Groups[1].Value, out int amount) || amount < 1)
                return false;

            long total = m.Groups[2].Value.Equals("h", StringComparison.OrdinalIgnoreCase) ? amount * 60L : amount;
            minutes = (int)Math.Min(total, PrevMaxMinutes);
            return true;
        }

        private static string PrevAgo(double minutes)
        {
            int total = (int)Math.Round(minutes);
            if (total < 60)
                return total == 1 ? "1 minute ago" : $"{total} minutes ago";
            int h = total / 60, m = total % 60;
            return m == 0 ? $"{h} h ago" : $"{h} h {m} min ago";
        }

        /// <summary>The !prev answer as chat messages that each stay under the chat size limit, one whole player per line.</summary>
        private List<string> BuildPrevPlayersText(int windowMinutes)
        {
            DateTime now = DateTime.UtcNow;
            var left = PreviousPlayers.ToList()
                .Where(p => p.State != PlayerState.InGame)
                .Select(p => (Player: p, Minutes: (now - DateTimeOffset.FromUnixTimeSeconds(p.leftTimestamp).UtcDateTime).TotalMinutes))
                .Where(x => x.Minutes <= windowMinutes)
                .OrderBy(x => x.Minutes)
                .ToList();

            string window = windowMinutes % 60 == 0 && windowMinutes >= 60 ? $"{windowMinutes / 60} h" : $"{windowMinutes} min";
            var lines = new List<string>
            {
                left.Count == 0 ? $"No players left in the last {window}." : $"Players who left in the last {window} ({left.Count}), newest first:"
            };

            foreach (var x in left.Take(PrevMaxShown))
                lines.Add($"{x.Player.Username} [{x.Player.SteamId}] ({x.Player.FisherID}) - left {PrevAgo(x.Minutes)}");

            if (left.Count > PrevMaxShown)
                lines.Add($"...and {left.Count - PrevMaxShown} more. Use a shorter time to see them.");

            var chunks = new List<string>();
            var current = new StringBuilder();
            foreach (string line in lines)
            {
                if (current.Length > 0 && current.Length + 1 + line.Length > PrevChunkChars)
                {
                    chunks.Add(current.ToString());
                    current.Clear();
                }
                if (current.Length > 0)
                    current.Append('\n');
                current.Append(line);
            }
            if (current.Length > 0)
                chunks.Add(current.ToString());
            return chunks;
        }
    }
}
