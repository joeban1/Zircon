using Library;
using System;
using System.Collections.Concurrent;
using System.Threading;

namespace Server.Envir
{
    public enum EnvirPhase
    {
        Stopped,
        Starting,
        Running,
        Stopping,
        Faulted
    }

    /// <summary>
    /// What a host program needs to run the simulation safely: a reliable phase, a stop request that can not be lost
    /// during start-up, confirmation of the final save, and a way to run work on the game thread.
    /// </summary>
    public static partial class SEnvir
    {
        private const int HostActionLimit = 50;

        private static readonly ConcurrentQueue<Action> HostActions = new ConcurrentQueue<Action>();

        private static volatile EnvirPhase _phase = EnvirPhase.Stopped;
        private static volatile bool _stopRequested;
        private static volatile string _fault;
        private static volatile bool _saveFailed;

        public static EnvirPhase Phase { get => _phase; private set => _phase = value; }
        public static bool StopRequested => _stopRequested;

        /// <summary>The first thing that went wrong in this run, or null.</summary>
        public static string Fault => _fault;

        /// <summary>True only when the last save of a run is known to have reached the disk.</summary>
        public static bool FinalSaveConfirmed { get; private set; }

        public static DateTime LastSaved { get; private set; }

        /// <summary>Why the log file can't be written, or null. The game goes on without it.</summary>
        public static string LogFault { get; private set; }

        private static void TryWriteLogs()
        {
            try
            {
                WriteLogs();
                LogFault = null;
            }
            catch (Exception ex)
            {
                //This runs on its own thread, where an error would end the whole program.
                if (LogFault == null) Log("The log file can't be written: " + ex.Message);
                LogFault = ex.Message;
            }
        }

        /// <summary>Asks the simulation to stop. Safe in any phase, including while it is still loading.</summary>
        public static void RequestStop()
        {
            if (Phase != EnvirPhase.Starting && Phase != EnvirPhase.Running) return;

            _stopRequested = true;
        }

        /// <summary>
        /// Runs work on the game thread, between two passes of the simulation. Returns false if nothing is running.
        /// </summary>
        public static bool TryRunOnGameThread(Action action)
        {
            ArgumentNullException.ThrowIfNull(action);

            if (Phase != EnvirPhase.Running || _stopRequested || HostActions.Count >= HostActionLimit) return false;

            HostActions.Enqueue(action);
            return true;
        }

        private static string DatabaseRoot = @".\Database\";

        /// <summary>
        /// Loads a database and prepares the world as a real start would, without opening the network or saving.
        /// Throws what a real start would have run into. Only for a separate process and a copy of the files.
        /// </summary>
        /// <param name="inspect">Looks at the world just before it is taken down again.</param>
        public static void TryStart(string databaseFolder, Action inspect = null)
        {
            if (Phase != EnvirPhase.Stopped || EnvirThread != null) throw new InvalidOperationException("The server is running.");

            DatabaseRoot = databaseFolder.TrimEnd('\\') + "\\";

            try
            {
                Now = Time.Now;
                StartEnvir();
                inspect?.Invoke();
            }
            finally
            {
                StopEnvir();
                DatabaseRoot = @".\Database\";
            }
        }

        private static void ProcessHostActions()
        {
            if (HostActions.IsEmpty) return;

            if (!HostActions.TryDequeue(out Action action)) return;

            try
            {
                action();
            }
            catch (Exception ex)
            {
                //A mistake in a host request must never stop the game.
                Log("Host request failed: " + ex);
            }
        }

        private static void PrepareRun()
        {
            NetworkStarted = false;
            FinalSaveConfirmed = false;
            _stopRequested = false;
            _saveFailed = false;
            _fault = null;
            HostActions.Clear();
            Phase = EnvirPhase.Starting;
        }

        private static void RunEnvir()
        {
            try
            {
                EnvirLoop();
            }
            catch (Exception ex)
            {
                ReportFault("Server failed to start or stop", ex);
                Log(ex.ToString());

                Started = false;

                try
                {
                    StopNetwork();
                }
                catch (Exception stopEx)
                {
                    Log(stopEx.ToString());
                }

                while (Saving) Thread.Sleep(1);

                StopEnvir();
            }
            finally
            {
                HostActions.Clear();

                TryWriteLogs();

                Phase = _fault == null && FinalSaveConfirmed ? EnvirPhase.Stopped : EnvirPhase.Faulted;
            }
        }

        private static void FinalSave()
        {
            while (Saving) Thread.Sleep(1);

            //After a crash Session is null: the state in memory can not be trusted, so the last good save is kept.
            if (Session == null) return;

            Session.BackUpDelay = 0;

            for (int attempt = 0; attempt < 4 && !FinalSaveConfirmed; attempt++)
            {
                _saveFailed = false;

                try
                {
                    Save();
                }
                catch (Exception ex)
                {
                    Saving = false;
                    ReportSaveFault(ex);
                }

                while (Saving) Thread.Sleep(1);

                FinalSaveConfirmed = !_saveFailed;

                if (!FinalSaveConfirmed) Thread.Sleep(250);
            }

            //An earlier failed save no longer matters once everything has been written.
            if (FinalSaveConfirmed && _fault == SaveFaultText) _fault = null;

            Log(FinalSaveConfirmed ? "Final save completed." : "FINAL SAVE FAILED. Players may have lost progress since the last save.");
        }

        private const string SaveFaultText = "Saving the player database failed. See the log.";

        private static void ReportSaveFault(Exception ex)
        {
            _saveFailed = true;
            _fault ??= SaveFaultText;
            Log("SAVE FAILED: " + ex);
        }

        private static void ReportFault(string what, Exception ex)
        {
            _fault ??= $"{what}: {ex.Message}";
        }
    }
}
