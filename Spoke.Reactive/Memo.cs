using System;
using System.Collections.Generic;

namespace Spoke {

    /// <summary>Delegate type for computing a memo's value</summary>
    public delegate T MemoBlock<T>(MemoBuilder s);

    /// <summary>
    /// Abstract base class for Memo<T>
    /// - Use Memo.Create() to create a memo that isn't attached to a tree. Dispose it when you're done
    /// - Use s.Memo() to create a memo that's disposed with the block that created it
    ///
    /// A memo computes when it's created. From then on, a dependency that changes marks it out of
    /// date, and it recomputes before any tree ticks. So an effect only ever sees memos that are up
    /// to date. A memo made with s.Memo() is attached to its tree, but the tree doesn't tick it.
    ///
    /// Memos recompute in the order they were created, so a memo runs after the memos it was built from.
    /// </summary>
    public abstract class Memo : IDisposable, Memo.Friend {

        // Internal methods used by MemoBuilder only
        internal interface Friend {
            void AddDynamicTrigger(ITrigger trigger);
            void OnCleanup(Action fn);
        }

        /// <summary>Creates a memo that recomputes when any signal it reads changes</summary>
        public static Memo<T> Create<T>(MemoBlock<T> selector, params ITrigger[] triggers)
            => new Memo<T>("Memo", selector, triggers);

        /// <summary>Creates a memo that recomputes when any signal it reads changes</summary>
        public static Memo<T> Create<T>(string name, MemoBlock<T> selector, params ITrigger[] triggers)
            => new Memo<T>(name, selector, triggers);

        // Guards against a memo that keeps invalidating itself, which would never let the trees tick
        const int MaxRunsPerSettle = 1000;

        static long createdCount;

        string name;
        DependencyTracker tracker;
        List<Action> cleanups;      // Declared by the last run. Null until one is declared
        Exception fault;            // Thrown by the last run, rethrown to anyone reading the memo
        long order = createdCount++;
        bool isOutOfDate;
        bool isComputing;
        bool isDisposed;
        long settleSeen = -1;       // MemoRuntime.SettleCount when this memo last ran in a settle
        int runsThisSettle;

        internal Memo(string name, IEnumerable<ITrigger> triggers) {
            this.name = name;
            tracker = new DependencyTracker(MarkOutOfDate);
            if (triggers != null) {
                foreach (var trigger in triggers) tracker.AddStatic(trigger);
            }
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

        /// <summary>Computes the next value. Returns true if it's different to the last.</summary>
        protected abstract bool Compute(MemoBuilder s);

        /// <summary>Notifies subscribers that the value changed.</summary>
        protected abstract void Notify();

        // Position in the order memos recompute
        internal long Order => order;

        // Throws if the value can't be read right now
        protected void CheckReadable() {
            if (isComputing) {
                throw new InvalidOperationException($"Memo '{this}' was read while it was computing. A memo can't depend on itself.");
            }
            if (fault != null) {
                throw new InvalidOperationException($"Memo '{this}' faulted on its last run", fault);
            }
        }

        // A dependency has changed
        void MarkOutOfDate() {
            if (isDisposed || isOutOfDate) return;
            isOutOfDate = true;
            // One that changes during the run is picked up when the run ends
            if (!isComputing) MemoRuntime.Schedule(this);
        }

        // Called by MemoRuntime, when it's this memo's turn to recompute
        internal void Run() {
            if (isDisposed || !isOutOfDate) return;
            if (settleSeen != MemoRuntime.SettleCount) {
                settleSeen = MemoRuntime.SettleCount;
                runsThisSettle = 0;
            }
            if (++runsThisSettle > MaxRunsPerSettle) {
                // Left faulted, so the trees can tick. It runs again when a dependency changes
                isOutOfDate = false;
                fault = new InvalidOperationException($"Memo '{this}' kept invalidating itself - possible infinite loop");
                SpokeError.Log($"Memo '{this}' faulted", fault);
                return;
            }
            Recompute();
        }

        // Also called by the subclass constructor, once it's ready to compute
        protected void Recompute() {
            isOutOfDate = false;
            isComputing = true;
            var hadFault = fault != null;
            var changed = false;
            tracker.BeginDynamic();
            try {
                RunCleanups();
                changed = Compute(new MemoBuilder(this));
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
            if (changed || hadFault != (fault != null)) Notify();
            if (changedOwnDependency) MemoRuntime.Schedule(this);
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

        void Friend.AddDynamicTrigger(ITrigger trigger) {
            if (!isComputing) {
                throw new InvalidOperationException("MemoBuilder is only valid while its MemoBlock is running");
            }
            tracker.AddDynamic(trigger);
        }

        void Friend.OnCleanup(Action fn) {
            if (!isComputing) {
                throw new InvalidOperationException("MemoBuilder is only valid while its MemoBlock is running");
            }
            (cleanups ?? (cleanups = new List<Action>())).Add(fn);
        }
    }

    /// <summary>
    /// A computed reactive value which updates when any of its triggers fire
    /// It takes a selector function (type MemoBlock<T>) which returns the new value
    /// It's best used for pure functions of other signals, ie: s.Memo(s => s.D(A) + s.D(B))
    /// </summary>
    public sealed class Memo<T> : Memo, ISignal<T> {
        Trigger<T> trigger = new Trigger<T>();
        MemoBlock<T> selector;
        T value;

        public T Now {
            get {
                CheckReadable();
                return value;
            }
        }

        public Memo(string name, MemoBlock<T> selector, params ITrigger[] triggers) : base(name, triggers) {
            this.selector = selector;
            Recompute();
        }

        protected override bool Compute(MemoBuilder s) {
            if (selector == null) return false;
            var next = selector(s);
            if (EqualityComparer<T>.Default.Equals(next, value)) return false;
            value = next;
            return true;
        }

        protected override void Notify() {
            trigger.Invoke(value);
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
    }

    /// <summary>
    /// DSL-style builder passed into MemoBlock
    /// It's minimal compared to EffectBuilder, since memos are intended to be pure functions
    /// </summary>
    public struct MemoBuilder {
        Memo memo;

        internal MemoBuilder(Memo memo) {
            this.memo = memo;
        }

        /// <summary>
        /// Dynamically adds a signal dependency to the memo, and returns its current value
        /// The memo will recompute when the signal changes value
        /// </summary>
        public U D<U>(ISignal<U> signal) {
            (memo as Memo.Friend).AddDynamicTrigger(signal);
            return signal.Now;
        }

        /// <summary>Attach a cleanup function, executed before the memo recomputes or is disposed</summary>
        public void OnCleanup(Action fn)
            => (memo as Memo.Friend).OnCleanup(fn);
    }

    // The memos' own runtime. It holds the memos that are out of date, and recomputes them in the
    // order they were created. To the Spoke runtime it's one tree, in a flush layer ahead of every
    // other tree. That's what brings memos up to date before any effect runs.
    internal static class MemoRuntime {
        static Heap<Memo> outOfDate = new Heap<Memo>((a, b) => a.Order.CompareTo(b.Order));
        static SpokeTree tree;
        static Action requestTick;
        static bool isSettling;

        // Number of times the tree has ticked. Memos use it to tell one tick from the next
        public static long SettleCount { get; private set; }

        public static void Schedule(Memo memo) {
            outOfDate.Insert(memo);
            if (isSettling) return; // The tick that's running will get to it
            if (tree == null || tree.Fault != null) {
                tree = new SpokeTree<LambdaEpoch>("Memos", new LambdaEpoch("Settle", s => {
                    requestTick = s.Ports.RequestTick;
                    return s => {
                        isSettling = true;
                        SettleCount++;
                        try {
                            while (outOfDate.Count > 0) outOfDate.RemoveMin().Run();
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
