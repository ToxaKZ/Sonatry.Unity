namespace Sonatry.Unity
{
    public readonly struct SpeechTranscript
    {
        public string UtteranceId { get; }
        public string Text { get; }
        public string Language { get; }
        public double RecognitionMs { get; }

        internal SpeechTranscript(string utteranceId, string text, string language, double recognitionMs)
        {
            UtteranceId = utteranceId;
            Text = text;
            Language = language;
            RecognitionMs = recognitionMs;
        }
    }
}
