namespace Sonatry.Unity
{
    public enum SpeechState
    {
        Unavailable,
        Preparing,
        Ready,
        RequestingPermission,
        Listening,
        Recognizing,
        TranscriptReady,
        Error
    }
}
