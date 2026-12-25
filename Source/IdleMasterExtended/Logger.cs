using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace IdleMasterExtended
{
    public static class Logger
    {
        private static readonly object LogLock = new object();

        // Next to the exe is not writable for standard users when the app
        // lives in Program Files — log into the per-user app folder instead.
        private static readonly string ExceptionPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "IdleMasterExtended", "error.log");

        public static void Exception(Exception ex, params string[] messages)
        {
            var contents = string.Concat(DateTime.Now, "   ", string.Join(Environment.NewLine, messages),
              Environment.NewLine, ex.ToString(), Environment.NewLine);
            Write(contents, ExceptionPath);
        }

        /// <summary>
        /// Plain diagnostic line (no exception). Goes to the same file so the
        /// whole timeline of a run — which mode ran, what the SDK returned,
        /// where a pipeline stalled — stays in one place.
        /// </summary>
        public static void Info(string message)
        {
            Write(DateTime.Now + "   " + message + Environment.NewLine, ExceptionPath);
        }

        private static void Write(string contents, string path)
        {
            // Logging must never break the app itself.
            try
            {
                Console.WriteLine(contents);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                using (TimedLock.Lock(LogLock))
                {
                    File.AppendAllText(path, contents, Encoding.UTF8);
                }
            }
            catch { /* best effort */ }
        }
    }


    // Thanks to Eric Gunnerson for recommending this be a struct rather
    // than a class - avoids a heap allocation.
    // Thanks to Change Gillespie and Jocelyn Coulmance for pointing out
    // the bugs that then crept in when I changed it to use struct...
    // Thanks to John Sands for providing the necessary incentive to make
    // me invent a way of using a struct in both release and debug builds
    // without losing the debug leak tracking.

    public struct TimedLock : IDisposable
    {
        public static TimedLock Lock(object o)
        {
            return Lock(o, TimeSpan.FromSeconds(10));
        }

        public static TimedLock Lock(object o, TimeSpan timeout)
        {
            var tl = new TimedLock(o);
            if (!Monitor.TryEnter(o, timeout))
            {
#if DEBUG
                GC.SuppressFinalize(tl.leakDetector);
#endif
                throw new LockTimeoutException();
            }

            return tl;
        }

        private TimedLock(object o)
        {
            target = o;
#if DEBUG
            leakDetector = new Sentinel();
#endif
        }
        private object target;

        public void Dispose()
        {
            Monitor.Exit(target);

            // It's a bad error if someone forgets to call Dispose,
            // so in Debug builds, we put a finalizer in to detect
            // the error. If Dispose is called, we suppress the
            // finalizer.
#if DEBUG
            GC.SuppressFinalize(leakDetector);
#endif
        }

#if DEBUG
        // (In Debug mode, we make it a class so that we can add a finalizer
        // in order to detect when the object is not freed.)
        private class Sentinel
        {
            ~Sentinel()
            {
                // If this finalizer runs, someone somewhere failed to
                // call Dispose, which means we've failed to leave
                // a monitor!
                Debug.Fail("Undisposed lock");
            }
        }
        private Sentinel leakDetector;
#endif

    }
    public class LockTimeoutException : ApplicationException
    {
        public LockTimeoutException()
          : base("Timeout waiting for lock")
        {
        }
    }
}