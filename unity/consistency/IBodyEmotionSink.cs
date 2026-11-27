namespace EmbodiedHuman
{
    /// <summary>
    /// The body channel of the consistency fan-out.
    ///
    /// When a character starts speaking with a resolved emotion, PersonalityDriver
    /// forwards the dominant emotion + strength to whatever body-motion system is
    /// attached, so the body's behavior matches the voice and the face.
    ///
    /// Implement this on the component that drives your body motion — e.g. the
    /// persona driver of the ARDY motion stream (see unity/motion and server/),
    /// an Animator wrapper, or nothing at all: the face and voice channels work
    /// with no body sink present.
    ///
    /// Unity's GetComponent&lt;IBodyEmotionSink&gt;() resolves interface-typed
    /// components, so no wiring beyond implementing the interface is needed.
    /// </summary>
    public interface IBodyEmotionSink
    {
        /// <summary>
        /// Called when speech with emotional content begins.
        /// </summary>
        /// <param name="dominant">Dominant emotion key (EmotionSpec.Keys), may be null.</param>
        /// <param name="strength">Personality-gain-adjusted intensity, 0..1.</param>
        /// <param name="restoreAfter">Seconds after which the body should return to its persona baseline.</param>
        void SetSpeechEmotion(string dominant, float strength, float restoreAfter);
    }
}
