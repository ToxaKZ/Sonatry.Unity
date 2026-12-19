namespace Sonatry.Unity
{
    public readonly struct SpeechCapabilities
    {
        public bool LocalAsrAvailable { get; }
        public string Language => "ru";
        public bool SupportsPartialTranscripts => false;
        public string ModelPath { get; }
        public string[] Devices { get; }

        internal SpeechCapabilities(bool available, string modelPath, string[] devices)
        {
            LocalAsrAvailable = available;
            ModelPath = modelPath;
            Devices = devices;
        }
    }
}
