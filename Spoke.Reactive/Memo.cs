using System;
using System.Collections.Generic;

namespace Spoke {

    /// <summary>Delegate type for computing a memo's value</summary>
    public delegate T MemoBlock<T>(MemoBuilder s);

    /// <summary>
    /// Static factory methods for Memo<T>
    /// - Use Memo.Create() to create a memo that isn't attached to a tree. Dispose it when you're done
    /// - Use s.Memo() to create a memo that's disposed with the block that created it
    /// </summary>
    public static class Memo {

        // Internal methods used by MemoBuilder and MemoRuntime
        internal interface Friend {
            void AddDynamicTrigger(ITrigger trigger);
            void OnCleanup(Action fn);
            long Order { get; }
            void Run(long settle);
        }

        /// <summary>Creates a memo that recomputes when any signal it reads changes</summary>
        public static Memo<T> Create<T>(MemoBlock<T> selector, params ITrigger[] triggers)
            => new Memo<T>("Memo", selector, triggers);

        /// <summary>Creates a memo that recomputes when any signal it reads changes</summary>
        public static Memo<T> Create<T>(string name, MemoBlock<T> selector, params ITrigger[] triggers)
            => new Memo<T>(name, selector, triggers);
    }

    /// <summary>
    /// A computed reactive value which updates when any of its triggers fire
    /// It takes a selector function (type MemoBlock<T>) which returns the new value
    /// It's best used for pure functions of other signals, ie: s.Memo(s => s.D(A) + s.D(B))
    ///
    /// A memo computes when it's created. From then on, a dependency that changes marks it out of
    /// date, and it recomputes before any tree ticks. So an effect only ever sees memos that are up
    /// to date.
    ///
    /// Memos recompute in the order they were created, so a memo runs after the memos it was built from.
    /// </summary>
    public sealed class Memo<T> : ISignal<T>, IDisposable, Memo.Friend {

        // Stops memos that never settle: ones in a cycle, or one that changes a signal it depends on
        const int MaxRunsPerSettle = 1000;

        Trigger<T> trigger = new Trigger<T>();
        MemoBlock<T> selector;
        T value;
        string name;
        DependencyTracker tracker;
        List<Action> cleanups;      // Declared by the last run
        Exception fault;            // Thrown by the last run, rethrown to anyone reading the memo
        long order;
        bool isOutOfDate;
        bool isComputing;
        bool isDisposed;
        long settleSeen = -1;       // The settle this memo last ran in
        int runsThisSettle;

        /// <summary>The current value of the memo</summary>
        public T Now {
            get {
                if (isComputing) {
                    throw new InvalidOperationException($"Memo '{this}' was read while it was computing. A memo can't depend on itself.");
                }
                if (fault != null) {
                    throw new InvalidOperationException($"Memo '{this}' faulted on its last run", fault);
                }
                return value;
            }
        }

        public Memo(string name, MemoBlock<T> selector, params ITrigger[] triggers) {
            this.name = name;
            this.selector = selector;
            order = (MemoRuntime.Local as MemoRuntime.Friend).NextOrder();
            tracker = new DependencyTracker(MarkOutOfDate);
            if (triggers != null) {
                foreach (var trigger in triggers) tracker.AddStatic(trigger);
            }
            Recompute();
        }

        public override string ToString() {
            return name ?? GetType().Name;
        }

        /// <summary>
        /// Stops the memo from recomputing, and runs any cleanup its last run declared.
        /// It keeps its last value.
        /// </summary>
        public void Dispose() {
            if (isDisposed) return;
            isDisposed = true;
            tracker.Dispose();
            RunCleanups();
        }

        /// <summary>Subscribes to value changes, returns unsubscribe handle</summary>
        public SpokeHandle Subscribe(Action action)
            => trigger.Subscribe(action);

        /// <summary>Subscribes to value changes, returns unsubscribe handle</summary>
        public SpokeHandle Subscribe(Action<T> action)
            => trigger.Subscribe(action);

        /// <summary>Unsubscribe the action. Prefer SpokeHandle.Dispose() instead</summary>
        public void Unsubscribe(Action action)
            => trigger.Unsubscribe(action);

        /// <summary>Unsubscribe the action. Prefer SpokeHandle.Dispose() instead</summary>
        public void Unsubscribe(Action<T> action)
            => trigger.Unsubscribe(action);

        void MarkOutOfDate() {
            if (isDisposed || isOutOfDate) return;
            isOutOfDate = true;
            // One that changes during the run is picked up when the run ends
            if (!isComputing) (MemoRuntime.Local as MemoRuntime.Friend).Schedule(this);
        }

        void Recompute() {
            isOutOfDate = false;
            isComputing = true;
            var hadFault = fault != null;
            var changed = false;
            tracker.BeginDynamic();
            try {
                RunCleanups();
                if (selector != null) {
                    var next = selector(new MemoBuilder(this));
                    if (!EqualityComparer<T>.Default.Equals(next, value)) {
                        value = next;
                        changed = true;
                    }
                }
                fault = null;
            } catch (Exception e) {
                fault = e;
                SpokeError.Log($"Memo '{this}' faulted", e);
            } finally {
                tracker.EndDynamic();
                isComputing = false;
            }
            var changedOwnDependency = isOutOfDate;
            // Faulting or recovering counts as a change, because readers need to find out
            if (changed || hadFault != (fault != null)) trigger.Invoke(value);
            if (changedOwnDependency) (MemoRuntime.Local as MemoRuntime.Friend).Schedule(this);
        }

        void RunCleanups() {
            if (cleanups == null) return;
            for (var i = cleanups.Count - 1; i >= 0; i--) {
                try {
                    cleanups[i]?.Invoke();
                } catch (Exception e) {
                    SpokeError.Log($"Cleanup failed in memo '{this}'", e);
                }
            }
            cleanups.Clear();
        }

        long Memo.Friend.Order => order;

        void Memo.Friend.Run(long settle) {
            if (isDisposed || !isOutOfDate) return;
            if (settleSeen != settle) {
                settleSeen = settle;
                runsThisSettle = 0;
            }
            runsThisSettle++;
            if (runsThisSettle > MaxRunsPerSettle) {
                // Stopped for the rest of this settle, so the trees can tick. It runs again when a
                // dependency changes
                isOutOfDate = false;
                if (runsThisSettle > MaxRunsPerSettle + 1) return;
                var hadFault = fault != null;
                fault = new InvalidOperationException($"Memo '{this}' ran {MaxRunsPerSettle} times without settling. It's in a cycle with other memos, or it changes a signal it depends on.");
                SpokeError.Log($"Memo '{this}' faulted", fault);
                // The memos that read this one fault in turn, which stops the rest of a cycle
                if (!hadFault) trigger.Invoke(value);
                return;
            }
            Recompute();
        }

        void Memo.Friend.AddDynamicTrigger(ITrigger trigger) {
            if (!isComputing) {
                throw new InvalidOperationException("MemoBuilder is only valid while its MemoBlock is running");
            }
            tracker.AddDynamic(trigger);
        }

        void Memo.Friend.OnCleanup(Action fn) {
            if (!isComputing) {
                throw new InvalidOperationException("MemoBuilder is only valid while its MemoBlock is running");
            }
            (cleanups ?? (cleanups = new List<Action>())).Add(fn);
        }
    }

    /// <summary>
    /// DSL-style builder passed into MemoBlock
    /// It's minimal compared to EffectBuilder, since memos are intended to be pure functions
    /// </summary>
    public struct MemoBuilder {
        Memo.Friend memo;

        internal MemoBuilder(Memo.Friend memo) {
            this.memo = memo;
        }

        /// <summary>
        /// Dynamically adds a signal dependency to the memo, and returns its current value
        /// The memo will recompute when the signal changes value
        /// </summary>
        public U D<U>(ISignal<U> signal) {
            memo.AddDynamicTrigger(signal);
            return signal.Now;
        }

        /// <summary>Attach a cleanup function, executed before the memo recomputes or is disposed</summary>
        public void OnCleanup(Action fn)
            => memo.OnCleanup(fn);
    }

    // The memos' own runtime. It holds the memos that are out of date, and recomputes them in the
    // order they were created. To the Spoke runtime it's one tree, in a flush layer ahead of every
    // other tree. That's what brings memos up to date before any effect runs.
    internal sealed class MemoRuntime : MemoRuntime.Friend {

        // Internal methods used by Memo<T> only
        internal interface Friend {
            long NextOrder();
            void Schedule(Memo.Friend memo);
        }

        internal static MemoRuntime Local { get; } = new MemoRuntime();

        Heap<Memo.Friend> outOfDate = new Heap<Memo.Friend>((a, b) => a.Order.CompareTo(b.Order));
        SpokeTree tree;
        Action requestTick;
        long createdCount;
        long settleCount;
        bool isSettling;

        long Friend.NextOrder()
            => createdCount++;

        void Friend.Schedule(Memo.Friend memo) {
            outOfDate.Insert(memo);
            if (isSettling) return; // The settle that's running will get to it
            if (tree == null || tree.Fault != null) {
                tree = new SpokeTree<LambdaEpoch>("Memos", new LambdaEpoch("Settle", s => {
                    requestTick = s.Ports.RequestTick;
                    return s => {
                        isSettling = true;
                        settleCount++;
                        try {
                            while (outOfDate.Count > 0) outOfDate.RemoveMin().Run(settleCount);
                        } finally {
                            isSettling = false;
                        }
                    };
                }), FlushMode.Auto, int.MinValue);
            }
            requestTick();
        }
    }
}
