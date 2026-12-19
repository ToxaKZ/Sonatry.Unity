using System;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace Sonatry.Unity
{
    internal sealed class SonatryWorker : IDisposable
    {
        private const int SampleRate = 16000;
        private readonly Process process;

        internal static string Name => Path.DirectorySeparatorChar == '\\' ? "sonatry-speech.exe" : "sonatry-speech";
        internal bool Alive => !process.HasExited;

        internal SonatryWorker(string executablePath, string modelPath)
        {
            var command = new ProcessStartInfo
            {
                FileName = executablePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            command.EnvironmentVariables["SONATRY_WORKER_MODEL"] = modelPath;
            process = Process.Start(command) ?? throw new IOException("Could not start Sonatry.");
            try
            {
                process.BeginErrorReadLine();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal Task<string> ReadReady() => Task.Run(ReadResponse);

        internal Task<string> Transcribe(float[] input, int rate, int channels)
        {
            return Task.Run(() =>
            {
                var pcm = EncodePcm(input, rate, channels);
                if (pcm == null)
                    return "{\"kind\":\"error\",\"code\":\"quiet_audio\"}";
                var stream = process.StandardInput.BaseStream;
                stream.Write(pcm, 0, pcm.Length);
                stream.Flush();
                return ReadResponse();
            });
        }

        private string ReadResponse()
        {
            return process.StandardOutput.ReadLine() ?? throw new EndOfStreamException("Sonatry stopped.");
        }

        private static byte[] EncodePcm(float[] input, int rate, int channels)
        {
            int frames = input.Length / channels;
            int sampleCount = (int)((long)frames * SampleRate / rate);
            if (sampleCount < SampleRate / 10)
                return null;

            var pcm = new byte[4 + sampleCount * sizeof(short)];
            BinaryPrimitives.WriteInt32LittleEndian(pcm, sampleCount);
            double inputPerSample = (double)rate / SampleRate;
            double energy = 0;
            for (int sample = 0; sample < sampleCount; sample++)
            {
                double start = sample * inputPerSample;
                double end = Math.Min(frames, (sample + 1) * inputPerSample);
                double value = 0;
                // Average overlapping input frames to downmix and attenuate aliasing.
                for (int frame = (int)start; frame < end; frame++)
                {
                    double weight = Math.Min(end, frame + 1) - Math.Max(start, frame);
                    for (int channel = 0; channel < channels; channel++)
                        value += input[frame * channels + channel] * weight;
                }
                value /= inputPerSample * channels;
                value = Math.Max(-1, Math.Min(1, value));
                energy += value * value;
                BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(4 + 2 * sample), (short)(value * short.MaxValue));
            }
            return Math.Sqrt(energy / sampleCount) >= 0.0008 ? pcm : null;
        }

        public void Dispose()
        {
            try
            {
                if (!process.HasExited)
                    process.Kill();
            }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            finally
            {
                process.Dispose();
            }
        }
    }
}
