# The Hidden-JSON Protocol

How the LLM's emotional intent reaches the consistency layer: a machine-readable
block appended to every reply, invisible to the audience.

## Wire format

The LLM is instructed (system prompt) to end every reply with one control block:

```
Really? I didn't expect that at all.
<<<GAP_PARAMS>>>
{"emotion": {"surprised": 0.8, "happy": 0.3}, "action": "raises eyebrows"}
<<<GAP_PARAMS_END>>>
```

`HiddenJsonProtocol.TryExtract` splits this into:

- **display text** — `Really? I didn't expect that at all.` → TTS and subtitles
- **json** — the control payload → `ParamPayload.TryParse` → `EmotionResolver`

## Payload schema (protocol v2)

```jsonc
{
  // 8-dim emotion, keys ⊂ EmotionSpec.Keys, values 0..1.
  // Usually 1-3 active dimensions; the resolver finds dominant + runner-up.
  "emotion": {"surprised": 0.8, "happy": 0.3},

  // Optional gesture phrase or catalog id — free text for generative motion,
  // or an id if you run a curated action library.
  "action": "raises eyebrows",

  // Optional direct param writes (manifest ids). Applied BEFORE emotion-resolved
  // expressions and win on conflict — use for deliberate one-off overrides.
  "params": {"expr_smile": 0.5},

  // Optional conversation-management slots, kept verbatim for your app layer.
  "slots": {},

  // Optional interview-style completion flag (for scripted data-collection
  // dialogue); ignore if your use case has no notion of "done".
  "done": false
}
```

## System-prompt fragment that produces this

```
After your spoken reply, output exactly one control block in this format:
<<<GAP_PARAMS>>>
{"emotion": {"<key>": <0..1>, ...}, "action": "<short gesture phrase or null>"}
<<<GAP_PARAMS_END>>>
Emotion keys: happy, angry, sad, afraid, disgusted, melancholic, surprised, calm.
Use 1-3 keys reflecting how YOU feel about what you are saying, not the topic.
Vary intensity honestly — most sentences are not at maximum emotion.
The audience never sees this block. Never mention it.
```

What we learned tuning this prompt:

- **"how you feel about what you are saying, not the topic"** matters — without
  it the LLM reports the *user's* presumed emotion or the topic's valence, and
  the avatar empathizes instead of expressing.
- Ask for variance explicitly. LLMs collapse to 0.5-flat everything otherwise,
  and flat emotion vectors produce the monotone consistency problem in reverse:
  consistent but boring.
- Do not ask for more than 3 active keys. Sparse reads as decisive; dense reads
  as noise.

## Defensive parsing — the part that saves you in production

LLMs mangle structured output in predictable ways. `ParamPayload.TryParse`
handles all of these instead of dropping the utterance's emotional content:

| failure mode | frequency | handling |
|---|---|---|
| emotion keys bare at top level (missing the `"emotion"` wrap) | occasional | first balanced `{...}` object with known emotion keys gets wrapped as `{"emotion": obj}` |
| valid JSON + trailing garbage | occasional | first balanced object is parsed, tail ignored |
| action as integer or `{"id": ...}` | rare | normalized to string |
| values as strings (`"0.8"`) | rare | parsed as float |
| unknown emotion keys | occasional | dropped individually, rest survives |
| missing end marker | rare | block dropped, display text truncated before the start marker |

Every dropped fragment is recorded in `payload.Dropped` — log it. The drop log
is the feedback signal for prompt tuning: when `unknown emotion key` spikes,
your prompt drifted or you switched models.

## Why hidden JSON instead of function calling

Function/tool calling would be the structured-output-native answer, and we use
it where available — but the hidden block has three practical advantages for
this architecture:

1. **One generation, one stream.** The emotion is emitted in the same stream as
   the words it describes, so sentence-level timing stays aligned when you split
   the reply into TTS chunks. Tool calls arrive in a separate structural
   position (often before/after the content), and per-sentence emotion mapping
   becomes guesswork.
2. **Model-agnostic.** Works identically on API models with no tool support,
   local models, and everything in between. The protocol is just text.
3. **Debuggable by reading.** Raw logs show exactly what the model intended per
   sentence. When the face does something wrong, the JSON tells you whether the
   intent was wrong or the rendering was — the single most valuable split when
   debugging a system this compositional.
