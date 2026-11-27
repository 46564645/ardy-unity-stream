using System;

namespace EmbodiedHuman
{
    /// <summary>
    /// Hidden-JSON protocol: strips the marked control block out of a raw LLM reply,
    /// returning displayable text and the JSON payload separately.
    ///
    /// The LLM is instructed (via system prompt) to append one block of machine-readable
    /// intent after its visible reply:
    ///
    ///   Really? I didn't expect that.
    ///   &lt;&lt;&lt;GAP_PARAMS&gt;&gt;&gt;
    ///   {"emotion": {"surprised": 0.8, "happy": 0.3}, "action": "raises eyebrows"}
    ///   &lt;&lt;&lt;GAP_PARAMS_END&gt;&gt;&gt;
    ///
    /// The audience never sees the block; the consistency layer consumes it.
    /// Pure C#, no Unity dependency.
    /// </summary>
    public static class HiddenJsonProtocol
    {
        public const string StartMarker = "<<<GAP_PARAMS>>>";
        public const string EndMarker = "<<<GAP_PARAMS_END>>>";

        /// <summary>
        /// Strip all marked blocks. No marker is valid input; a missing end marker
        /// returns false and drops everything after the start marker.
        /// </summary>
        public static bool TryExtract(string raw, out string displayText, out string json, out string error)
        {
            displayText = raw ?? string.Empty;
            json = null;
            error = null;

            int start = displayText.IndexOf(StartMarker, StringComparison.Ordinal);
            if (start < 0)
                return true;

            int end = displayText.IndexOf(EndMarker, start + StartMarker.Length, StringComparison.Ordinal);
            if (end < 0)
            {
                error = "Hidden JSON missing end marker";
                displayText = displayText.Substring(0, start).Trim();
                return false;
            }

            json = displayText.Substring(start + StartMarker.Length, end - start - StartMarker.Length).Trim();
            displayText = (displayText.Substring(0, start) + displayText.Substring(end + EndMarker.Length)).Trim();

            if (json.Length == 0)
            {
                error = "Hidden JSON empty";
                return false;
            }

            // Normal replies contain no markers; when several blocks appear, keep only the
            // first JSON payload and strip the rest.
            int next = displayText.IndexOf(StartMarker, StringComparison.Ordinal);
            while (next >= 0)
            {
                int nextEnd = displayText.IndexOf(EndMarker, next + StartMarker.Length, StringComparison.Ordinal);
                if (nextEnd < 0)
                {
                    displayText = displayText.Substring(0, next).Trim();
                    break;
                }
                displayText = (displayText.Substring(0, next) + displayText.Substring(nextEnd + EndMarker.Length)).Trim();
                next = displayText.IndexOf(StartMarker, StringComparison.Ordinal);
            }

            return true;
        }
    }
}
