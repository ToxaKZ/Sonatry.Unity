using System;

namespace Sonatry.Unity
{
    [Serializable]
    internal sealed class WorkerMessage
    {
        public string kind = null;
        public string text = null;
        public string language = null;
        public string code = null;
        public string message = null;
    }
}
