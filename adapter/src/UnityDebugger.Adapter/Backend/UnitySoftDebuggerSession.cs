using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mono.Debugger.Soft;
using Mono.Debugging.Soft;

namespace UnityDebugger.Adapter.Backend
{
    internal enum ResumeOrigin
    {
        UserControl,
        AutoException,
        InternalDetach,
        InternalGoto,
    }

    internal sealed class ResumeContext
    {
        private int emitted;
        private long epoch;

        public ResumeContext(
            ResumeOrigin origin,
            long threadId,
            long epoch)
        {
            Origin = origin;
            ThreadId = threadId;
            this.epoch = epoch;
        }

        public ResumeOrigin Origin { get; }
        public long ThreadId { get; }
        public long Epoch => Volatile.Read(ref epoch);

        public void AssignEpoch(long value)
        {
            if (value > 0)
                Interlocked.CompareExchange(ref epoch, value, 0);
        }

        public bool TryMarkEmitted() =>
            Interlocked.Exchange(ref emitted, 1) == 0;
    }

    internal sealed class UnitySoftDebuggerSession : SoftDebuggerSession
    {
        private static readonly AsyncLocal<ResumeContext?> CurrentResumeContext =
            new AsyncLocal<ResumeContext?>();
        [ThreadStatic]
        private static ActiveEnqueueScope? activeEnqueueScope;

        private readonly struct ActiveEnqueueScope
        {
            public ActiveEnqueueScope(
                UnitySoftDebuggerSession session,
                ResumeContext context)
            {
                Session = session;
                Context = context;
            }

            public UnitySoftDebuggerSession Session { get; }
            public ResumeContext Context { get; }
        }

        // Lock DAG (strictly acyclic):
        //   resumeEnqueueLock -> resumeQueueLock (leaf)
        //   resumeEnqueueLock -> DebuggerSession.slock -> actionsQueue
        //   resumeEnqueueLock -> DebuggerSession.slock -> resumeQueueLock (sync dispatch)
        //   DebuggerSession.slock -> resumeQueueLock (async dispatch worker)
        // Never acquire resumeEnqueueLock inside OnContinue/OnNextLine/OnStepLine/OnFinish.
        private readonly object resumeEnqueueLock = new object();
        private readonly object resumeQueueLock = new object();
        private readonly Queue<ResumeContext> pendingContinueContexts =
            new Queue<ResumeContext>();
        private readonly Queue<ResumeContext> pendingStepLineContexts =
            new Queue<ResumeContext>();
        private readonly Queue<ResumeContext> pendingNextLineContexts =
            new Queue<ResumeContext>();
        private readonly Queue<ResumeContext> pendingFinishContexts =
            new Queue<ResumeContext>();

        private int faulted;
        private int forceDisconnectStarted;
        private int disposeStarted;

        internal event Action<ResumeContext>? Resumed;

        internal bool IsFaulted => Volatile.Read(ref faulted) != 0;

        internal void ContinueWithContext(ResumeContext context) =>
            EnqueueAndDispatch(
                pendingContinueContexts,
                context,
                () => Continue());

        internal void StepLineWithContext(ResumeContext context) =>
            EnqueueAndDispatch(
                pendingStepLineContexts,
                context,
                () => StepLine());

        internal void NextLineWithContext(ResumeContext context) =>
            EnqueueAndDispatch(
                pendingNextLineContexts,
                context,
                () => NextLine());

        internal void FinishWithContext(ResumeContext context) =>
            EnqueueAndDispatch(
                pendingFinishContexts,
                context,
                () => Finish());

        internal void StepIntoTargetWithContext(
            long threadId,
            SoftStepInTarget target,
            ResumeContext context) =>
            ExecuteWithResumeContext(
                context,
                () => StepIntoTarget(threadId, target));

        internal void GotoWithContext(
            long threadId,
            SoftGotoTarget target,
            ResumeContext context) =>
            ExecuteWithResumeContext(
                context,
                () => Goto(threadId, target));

        internal void BindActiveEnqueueEpoch(long epoch)
        {
            var scope = activeEnqueueScope;
            if (scope.HasValue && ReferenceEquals(scope.Value.Session, this))
                scope.Value.Context.AssignEpoch(epoch);
        }

        internal void EnqueueAndDispatch(
            Queue<ResumeContext> queue,
            ResumeContext context,
            Action dispatchAction)
        {
            if (context == null)
                throw new ArgumentNullException(nameof(context));
            if (dispatchAction == null)
                throw new ArgumentNullException(nameof(dispatchAction));

            lock (resumeEnqueueLock)
            {
                lock (resumeQueueLock)
                {
                    queue.Enqueue(context);
                }

                var previousEnqueue = activeEnqueueScope;
                activeEnqueueScope = new ActiveEnqueueScope(this, context);
                try
                {
                    dispatchAction();
                }
                catch
                {
                    RemovePendingContext(queue, context);
                    throw;
                }
                finally
                {
                    activeEnqueueScope = previousEnqueue;
                }
            }
        }

        internal static void ExecuteWithResumeContext(
            ResumeContext? context,
            Action action)
        {
            var previous = CurrentResumeContext.Value;
            CurrentResumeContext.Value = context;
            try
            {
                action();
            }
            finally
            {
                CurrentResumeContext.Value = previous;
            }
        }

        internal ResumeContext? DequeueContinueContextForTest() =>
            DequeueContext(pendingContinueContexts);

        internal void EnqueueContinueForTest(
            ResumeContext context,
            Action dispatchAction) =>
            EnqueueAndDispatch(
                pendingContinueContexts,
                context,
                dispatchAction);

        internal void DispatchContinueCallbackForTest(Action baseOnContinue) =>
            ExecuteWithResumeContext(
                DequeueContext(pendingContinueContexts),
                baseOnContinue);

        internal void DispatchStepLineCallbackForTest(Action baseOnStepLine) =>
            ExecuteWithResumeContext(
                DequeueContext(pendingStepLineContexts),
                baseOnStepLine);

        internal void DispatchNextLineCallbackForTest(Action baseOnNextLine) =>
            ExecuteWithResumeContext(
                DequeueContext(pendingNextLineContexts),
                baseOnNextLine);

        internal void DispatchFinishCallbackForTest(Action baseOnFinish) =>
            ExecuteWithResumeContext(
                DequeueContext(pendingFinishContexts),
                baseOnFinish);

        internal void EnqueueStepLineForTest(
            ResumeContext context,
            Action dispatchAction) =>
            EnqueueAndDispatch(
                pendingStepLineContexts,
                context,
                dispatchAction);

        internal void EnqueueNextLineForTest(
            ResumeContext context,
            Action dispatchAction) =>
            EnqueueAndDispatch(
                pendingNextLineContexts,
                context,
                dispatchAction);

        internal void EnqueueFinishForTest(
            ResumeContext context,
            Action dispatchAction) =>
            EnqueueAndDispatch(
                pendingFinishContexts,
                context,
                dispatchAction);

        internal void InvokeOnResumedForTest() =>
            OnResumed();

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
            ClearPendingResumeContexts();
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
            ClearPendingResumeContexts();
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

        protected override void OnContinue() =>
            ExecuteWithResumeContext(
                DequeueContext(pendingContinueContexts),
                () => base.OnContinue());

        protected override void OnStepLine() =>
            ExecuteWithResumeContext(
                DequeueContext(pendingStepLineContexts),
                () => base.OnStepLine());

        protected override void OnNextLine() =>
            ExecuteWithResumeContext(
                DequeueContext(pendingNextLineContexts),
                () => base.OnNextLine());

        protected override void OnFinish() =>
            ExecuteWithResumeContext(
                DequeueContext(pendingFinishContexts),
                () => base.OnFinish());

        protected override void OnResumed()
        {
            base.OnResumed();
            if (IsFaulted)
                return;
            var context = CurrentResumeContext.Value;
            if (context != null)
                Resumed?.Invoke(context);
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

        private ResumeContext? DequeueContext(Queue<ResumeContext> queue)
        {
            lock (resumeQueueLock)
            {
                return queue.Count > 0 ? queue.Dequeue() : null;
            }
        }

        private void RemovePendingContext(
            Queue<ResumeContext> queue,
            ResumeContext target)
        {
            lock (resumeQueueLock)
            {
                if (queue.Count == 0)
                    return;
                var retained = new List<ResumeContext>(queue.Count);
                var removed = false;
                while (queue.Count > 0)
                {
                    var item = queue.Dequeue();
                    if (!removed && ReferenceEquals(item, target))
                    {
                        removed = true;
                        continue;
                    }
                    retained.Add(item);
                }
                foreach (var item in retained)
                    queue.Enqueue(item);
            }
        }

        private void ClearPendingResumeContexts()
        {
            lock (resumeQueueLock)
            {
                pendingContinueContexts.Clear();
                pendingStepLineContexts.Clear();
                pendingNextLineContexts.Clear();
                pendingFinishContexts.Clear();
            }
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
