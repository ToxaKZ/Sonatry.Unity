namespace Sonatry.Unity
{
    public readonly struct SpeechError
    {
        public string Code { get; }
        public string Message { get; }

        internal SpeechError(string code, string message)
        {
            Code = code;
            Message = message;
        }
    }
}
