using System;
using System.Threading;
using System.Threading.Tasks;
using Mono.Debugger.Soft;
using Mono.Debugging.Soft;

namespace UnityDebugger.Adapter.Backend
{
    internal sealed class UnitySoftDebuggerSession : SoftDebuggerSession
    {
        private int faulted;
        private int forceDisconnectStarted;
        private int disposeStarted;

        internal bool IsFaulted => Volatile.Read(ref faulted) != 0;

        internal void CancelAsyncEvaluationsSynchronously()
        {
            OnCancelAsyncEvaluations();
        }

        internal void MarkFaulted()
        {
            // Setting HasExited before any ForceDisconnect/Dispose path
            // structurally prevents SoftDebuggerSession.Dispose() from
            // scheduling vm.Exit(0) against the Unity process.
            Interlocked.Exchange(ref faulted, 1);
            HasExited = true;
        }

        internal ForceDisconnectOutcome MarkFaultedAndForceDisconnect(
            int timeoutMilliseconds,
            Func<bool>? forceDisconnectAction = null)
        {
            MarkFaulted();
            if (Interlocked.Exchange(ref forceDisconnectStarted, 1) != 0)
                return ForceDisconnectOutcome.AlreadyDisconnected;

            var vm = VirtualMachine;
            if (forceDisconnectAction == null && vm == null)
                return ForceDisconnectOutcome.AlreadyDisconnected;

            var action = forceDisconnectAction ?? (() =>
            {
                vm!.ForceDisconnect();
                return true;
            });

            return ExecuteForceDisconnectWithTimeout(
                action,
                timeoutMilliseconds);
        }

        internal static ForceDisconnectOutcome ExecuteForceDisconnectWithTimeout(
            Func<bool> action,
            int timeoutMilliseconds)
        {
            var boundedTimeout = Math.Max(1, timeoutMilliseconds);
            var task = Task.Run(action);
            try
            {
                if (!task.Wait(boundedTimeout))
                {
                    ObserveLateFault(task);
                    return ForceDisconnectOutcome.TimedOut;
                }
                return task.Result
                    ? ForceDisconnectOutcome.Succeeded
                    : ForceDisconnectOutcome.AlreadyDisconnected;
            }
            catch (AggregateException exception)
            {
                var flattened = exception.Flatten();
                var inner = flattened.InnerExceptions.Count == 1
                    ? flattened.InnerExceptions[0]
                    : exception.InnerException ?? exception;
                if (inner is VMDisconnectedException)
                    return ForceDisconnectOutcome.AlreadyDisconnected;
                return ForceDisconnectOutcome.Failed;
            }
            catch (VMDisconnectedException)
            {
                return ForceDisconnectOutcome.AlreadyDisconnected;
            }
            catch
            {
                return ForceDisconnectOutcome.Failed;
            }
        }

        internal bool TryDisposeBounded(
            int timeoutMilliseconds,
            Action? disposeAction = null)
        {
            if (Interlocked.Exchange(ref disposeStarted, 1) != 0)
                return true;
            if (IsFaulted)
                HasExited = true;

            var action = disposeAction ?? (() => base.Dispose());
            if (!IsFaulted)
            {
                action();
                return true;
            }

            if (timeoutMilliseconds <= 0)
            {
                // When ForceDisconnect failed or timed out, the underlying
                // transport/slock may still be wedged; skip scheduling
                // base.Dispose() to avoid spawning another permanently
                // blocked worker while disposeStarted remains claimed.
                return false;
            }

            var task = Task.Run(action);
            try
            {
                if (!task.Wait(timeoutMilliseconds))
                {
                    ObserveLateFault(task);
                    return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        public override void Dispose()
        {
            if (IsFaulted)
            {
                HasExited = true;
                TryDisposeBounded(
                    InspectionTimeoutBudget
                        .MaxFaultedCleanupTimeoutMilliseconds);
                return;
            }
            if (Interlocked.Exchange(ref disposeStarted, 1) != 0)
                return;
            base.Dispose();
        }

        protected override void OnExit()
        {
            if (IsFaulted)
            {
                HasExited = true;
                return;
            }
            Detach();
        }

        internal static void ObserveLateFault(Task task)
        {
            task.ContinueWith(
                completed => _ = completed.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted |
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }
}
