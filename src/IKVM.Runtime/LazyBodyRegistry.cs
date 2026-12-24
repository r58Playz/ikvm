/*
  Copyright (C) 2002-2015 Jeroen Frijters

  This software is provided 'as-is', without any express or implied
  warranty.  In no event will the authors be held liable for any damages
  arising from the use of this software.

  Permission is granted to anyone to use this software for any purpose,
  including commercial applications, and to alter it and redistribute it
  freely, subject to the following restrictions:

  1. The origin of this software must not be misrepresented; you must not
     claim that you wrote the original software. If you use this software
     in a product, an acknowledgment in the product documentation would be
     appreciated but is not required.
  2. Altered source versions must be plainly marked as such, and must not be
     misrepresented as being the original software.
  3. This notice may not be removed or altered from any source distribution.

  Jeroen Frijters
  jeroen@frijters.net
  
*/
using System;
using System.Collections.Generic;
using System.Threading;

#if IMPORTER
using IKVM.Reflection.Emit;
#else
using System.Reflection.Emit;
#endif

namespace IKVM.Runtime
{

    /// <summary>
    /// Everything the lazy-body trampoline needs at first execution in order to recompile a method body.
    /// </summary>
    /// <remarks>
    /// The trampoline is emitted code and can only carry immediates, so it carries an integer id into this
    /// table rather than object references. Entries are never removed: the id is baked into a method body that
    /// lives as long as the type, so reusing ids would let one method's trampoline recompile another's body.
    /// </remarks>
    static class LazyBodyRegistry
    {

        // wasm fork: IKVM_LAZY_WATCH=<java class>.<method>[,<java class>.<method>...] traces those methods' in-place
        // relinks -- candidacy and dependencies, waits on unpublished classes (at every power-of-two probe, naming the
        // first one still unpublished), queueing, and what the batch did with each. For a hot method that stays
        // generation 1 when the aggregate counters cannot say why (the `stuck` list names only the first 48, all from
        // boot). Off unless set.
        static readonly string[] watch = JVM.SafeGetEnvironmentVariable("IKVM_LAZY_WATCH")?.Split(',');

        internal static bool IsWatched(string className, string methodName)
        {
            if (watch == null || className == null || methodName == null)
                return false;

            foreach (var w in watch)
                if (w.Length == className.Length + 1 + methodName.Length && w.StartsWith(className, StringComparison.Ordinal) && w[className.Length] == '.' && w.EndsWith(methodName, StringComparison.Ordinal))
                    return true;

            return false;
        }

        internal sealed class Entry
        {

            /// <summary>The ClassFile the first generation was compiled from. Reparse() is called on it,
            /// because MethodAnalyzer has already rewritten this one's opcodes in place. Null under
            /// IKVM_LAZY_SLIM, which keeps <see cref="Source"/> instead.</summary>
            internal ClassFile ClassFile;

            /// <summary>wasm fork (R484, IKVM_LAZY_SLIM): what a reparse needs, without the first parse.</summary>
            internal ClassFile.ReparseSource Source;

            /// <summary>A fresh parse of this entry's class, or null when it cannot be reparsed (constant-pool
            /// patches) or the entry has released its source (terminal).</summary>
            internal ClassFile Reparse() => Source != null ? Source.Reparse() : ClassFile?.Reparse();

            /// <summary>One key per class, for FlushRelinkBatch's per-class reparse cache.</summary>
            internal object ReparseKey => (object)Source ?? ClassFile;

            /// <summary>wasm fork (R484): drop what only a future recompile needed. Called once the entry is terminal
            /// (RelinkState 2), after which RelinkBody returns at its first test and nothing reparses it.</summary>
            internal void Release()
            {
                if (JVM.LazySlim == false)
                    return;
                if (ClassFile != null || Source != null || TypeBuilder != null)
                    Interlocked.Increment(ref LazyBodyStats.Released);
                ClassFile = null;
                Source = null;
                TypeBuilder = null;
                Host = null;
            }

            /// <summary>Index into ClassFile.Methods, not a name+signature lookup: overloads that differ only
            /// in erased signature would resolve ambiguously by name.</summary>
            internal int MethodIndex;

            internal RuntimeByteCodeJavaType Wrapper;

            /// <summary>This entry's index in the registry, stamped by <see cref="Add"/>.</summary>
            internal int Id;

            internal RuntimeJavaType Host;

            /// <summary>The already-baked TypeBuilder. Used as the DynamicMethod owner when it is usable as
            /// one, and as the FinishContext's type otherwise.</summary>
            internal TypeBuilder TypeBuilder;

            internal RuntimeJavaMethod Method;

            /// <summary>The declaring types whose unloadability caused this method's generation-1
            /// <c>__dynamic_*</c> field or method instructions.</summary>
            internal string[] Dependencies = Array.Empty<string>();

            /// <summary>0 = waiting for dependencies, 1 = queued for the only recompile, 2 = terminal.</summary>
            internal int RelinkState;

            /// <summary>Number of Gen1 invocations skipped between dependency probes. Grows from 1 through
            /// 4 and 16 to a cap of 64 while a dependency remains unloaded.</summary>
            internal int RetryDelay;

            /// <summary>wasm fork (R357): dependency probes that found a dependency unpublished.</summary>
            internal int Waits;

            /// <summary>wasm fork (IKVM_LAZY_PARTIAL): 1 once RelinkBody stopped waiting for the dependencies and queued the
            /// entry anyway. Only ever set; FlushRelinkBatch then admits a generation 2 whose remaining __dynamic_*
            /// references all name dependencies that are still unpublished.</summary>
            internal int Partial;

            /// <summary>wasm fork (IKVM_LAZY_SIGLOAD): 0 = signature classes not loaded, 1 = a thread is loading them, 2 = done.
            /// Only moves forward, so an entry loads once.</summary>
            internal int SigLoaded;

            /// <summary>The first dependency the loader does not report as published, or null.</summary>
            internal string FirstUnpublished()
            {
                for (int i = 0; i < Dependencies.Length; i++)
                    if (!Wrapper.ClassLoader.IsClassPublished(Dependencies[i]))
                        return Dependencies[i];

                return null;
            }

            internal bool DependenciesLoaded()
            {
                for (int i = 0; i < Dependencies.Length; i++)
                    if (!Wrapper.ClassLoader.IsClassPublished(Dependencies[i]))
                        return false;

                return true;
            }

        }

        static readonly List<Entry> entries = new List<Entry>();

        /// <summary>
        /// Registers <paramref name="entry"/> and returns the id to bake into the trampoline.
        /// </summary>
        internal static int Add(Entry entry)
        {
            lock (entries)
            {
                entries.Add(entry);
                entry.Id = entries.Count - 1;
                return entry.Id;
            }
        }

        /// <summary>
        /// The entry for <paramref name="id"/>, or null if the id is out of range.
        /// </summary>
        /// <remarks>
        /// Range-checked rather than asserted: a stale or corrupted id must degrade to "run the first-generation
        /// helper", never to an index out of range on a hot path in a worker thread.
        /// </remarks>
        internal static Entry Get(int id)
        {
            lock (entries)
            {
                return id >= 0 && id < entries.Count ? entries[id] : null;
            }
        }

        /// <summary>
        /// wasm fork (IKVM_LAZY_PARTIAL): partial relinks whose left-over dependencies have ALL been published since -- the
        /// methods a generation 3 would convert. A measurement for deciding whether one is worth building, nothing more.
        /// </summary>
        internal static int PartialLeftoverPublished()
        {
            var n = 0;
            lock (entries)
            {
                foreach (var e in entries)
                    if (e != null && e.Wrapper != null && System.Threading.Volatile.Read(ref e.Partial) == 1 && e.DependenciesLoaded())
                        n++;
            }
            return n;
        }

    }

    /// <summary>
    /// Candidacy census for the lazy-body path.
    /// </summary>
    /// <remarks>
    /// Exists because the gate silently rejecting everything is indistinguishable from the gate not running:
    /// an earlier version of it consulted analyzer-assigned opcode state from inside FinishContext, which runs
    /// BEFORE the analyzer assigns it, and produced zero candidates while looking perfectly healthy. Counting
    /// each rejection reason separately makes that failure mode loud -- "nodyn=15569" is a working gate,
    /// "seen=0" is a gate that never ran.
    /// </remarks>
    static class LazyBodyStats
    {

        /// <summary>
        /// Whether the stat lines print ([IKVM lazybody] eval..., [IKVM indy]...): in the browser, where the measurement
        /// pipeline reads them, and in ikvmc; elsewhere, a desktop java, only with IKVM_STATS=1.
        /// </summary>
#if IMPORTER
        internal static readonly bool Enabled = true;
#elif NET
        internal static readonly bool Enabled = OperatingSystem.IsBrowser() || Environment.GetEnvironmentVariable("IKVM_STATS") == "1";
#else
        internal static readonly bool Enabled = Environment.GetEnvironmentVariable("IKVM_STATS") == "1";
#endif


        internal static int Seen;
        // wasm fork (R514): relink-drain refusals (ByteCodeHelper.InRelinkDrain): a finish of an unfinished type, a Java loader call
        internal static int DrainFinishRefused;
        internal static int DrainLoadRefused;
        // wasm fork: HotSpot verifier loads (VerifierLoads): pairs recorded, types with pending loads, drains per link
        // point, classes defined while a drain ran, loads that failed (swallowed), drains the relink drain refused
        internal static int VerifyPairs;
        internal static int VerifyTypes;
        internal static int VerifyDrainInit;
        internal static int VerifyDrainCctor;
        internal static int VerifyDrainReflect;
        internal static int VerifyLoadNew;
        internal static int VerifyLoadFail;
        internal static int VerifyDrainRefused;
        // wasm fork: resolution errors remembered / rethrown from the per-class cache (JVMS §5.4.3)
        internal static int ResErrSaved;
        internal static int ResErrHit;
        // wasm fork: no-load links that met a class still being defined and took the unloadable placeholder
        internal static int PendingNoLoad;
        // wasm fork: compile-time intrinsics declined because lazy linking left a type they need unloaded
        internal static int LmfLazyBail;
        internal static int VhLazyBail;
        // wasm fork: superinterface initializations emitted into class initializers (JLS 12.4.2 step 7), and
        // Unsafe.allocateInstance calls that initialized their class
        internal static int SuperIfaceTriggers;
        internal static int AllocInit;
        internal static int Released;             // wasm fork (R484): terminal entries that dropped their reparse source
        internal static int Accepted;
        internal static int RejShape;             // abstract/native/no instructions, or <init>/<clinit>
        internal static int RejNoDynamic;         // nothing dynamic to gain from a second generation
        internal static int OperandOnly;          // wasm fork (R354): candidates ONLY because of an unloadable class operand
        internal static int TypeOnly;             // wasm fork (typed-spindle P1-0): candidates ONLY because of an unloadable field type
        // ... and the loads that pay for it: an erased field's value cast to its now-loadable constant-pool type
        // (Compiler.EmitRetypedFieldCast), counted per EMITTED cast in any compile, so 0 with IKVM_LAZY_TYPEDEPS=1 means
        // the path never fired. Gen2 is the subset emitted by a relink recompile, including ones later declined.
        internal static int FieldRetyped;
        internal static int FieldRetypedGen2;
        internal static int ReturnRetyped;       // IKVM_LAZY_RETYPE_RET: call results cast once to their now-loadable type
        internal static int ArgRetyped;          // IKVM_LAZY_RETYPE_ARGS: erased parameters held in a typed local from the entry check on (counted per compile, including recompiles later declined)
        internal static int InstrUnchecked;      // IKVM_INSTR_ERASED_UNCHECKED (an instrument): erased-class casts emitted as Unsafe.As<T>
        internal static int VStoreProven;        // IKVM_LAZY_VERIFY_STORES bit 1: erased-field stores proven at compile time
        internal static int VStoreCast;          // ... checked with a castclass at the store
        internal static int VStoreRuntime;       // ... checked by CheckErasedFieldStore (compile-time sites)
        internal static int VStoreRuntimeCalls;  // ... CheckErasedFieldStore executions with a non-null value
        internal static int VStoreRuntimeNoCache; // ... of which resolved a type with no InstanceCheck (not finished), leaving the site's cache empty
        internal static int VStoreBinderCast;    // ... dynamic putfield direct binders that cast to the field's real type
        internal static int VStoreBinderDecline; // ... dynamic putfield direct binders declined (type not loaded in the declaring loader)
        internal static int VStoreReadElided;    // ... retyped reads of erased class fields emitted as Unsafe.As<T>
        internal static int VStoreRtCross;       // ... runtime-checked because the writer is in another loader than the field
        internal static int VStoreRtUnloaded;    // ... runtime-checked because the field's type was not loaded in the writer (of which generation 2: VStoreRtUnloadedGen2)
        internal static int VStoreRtUnloadedGen2;
        internal static int ArgIfaceSkipped;     // IKVM_LAZY_ARG_IFACE: generation-2 entry checks of erased interface parameters left out
        internal static int CastMemoSites;   // IKVM_CAST_MEMO: retyped field reads compiled through a memo (plan abstract-hatching-stearns L1)
        internal static int PrivilegedDirect;     // wasm fork (R408): privileged invokes compiled as a direct call (IKVM_PRIVILEGED_DIRECT=1)
        internal static int PrivilegedBinder;
        internal static int DefaultImplResolved;   // wasm fork (R412): relink targets resolved to a default method's `<default>` helper
        internal static int DefaultImplByToken;    // ... of those, overloads with equal erased parameter types told apart by the helper's token (M61)
        internal static int DefaultImplUnresolved; // ... no single match (left generation 1)     // ... and through the dynamic binder (knob off, or a constructor / CallerID / unresolved target)
        internal static int NoDynSig;             // wasm fork (plan2x F7a): no dynamic member/operand, but an unloadable PARAMETER -- counted with IKVM_LAZY_SIGDEPS on or off
        internal static int SigOnly;              // ... and admitted on those parameters (IKVM_LAZY_SIGDEPS=1)
        internal static int StuckNamed;           // wasm fork (R357): entries named for 64 unanswered dependency probes

        // wasm fork (IKVM_LAZY_PARTIAL): stuck entries relinked without their unpublished dependencies. Queued counts the
        // decision in RelinkBody, accepted/refused the outcome in FlushRelinkBatch. The rest of queued came out clean (a
        // dependency loaded meanwhile; counted in gen2 clean), failed to emit, or is still in flight.
        internal static int PartialQueued;
        internal static int PartialAccepted;      // generation 2 installed with __dynamic_* left only on unpublished dependencies
        internal static int PartialRefused;       // generation 2 still dynamic on something else: declined, as without the knob

        // wasm fork (IKVM_LAZY_SIGLOAD): entries counts methods whose signature classes RelinkBody loaded; loaded / failed /
        // already count the CLASSES (loaded, not found or threw, published by then); deferred counts probes that found the
        // thread inside a class load or definition and waited for the next one.
        internal static int SigLoadEntries;
        internal static int SigLoadLoaded;
        internal static int SigLoadFailed;
        internal static int SigLoadAlready;
        internal static int SigLoadDeferred;

        // wasm fork (IKVM_LINK_MISS_CACHE): link-time probes of the bootstrap loader for a name it does not have: searched for,
        // and answered from the remembered misses
        internal static int LinkMissSearched;
        internal static int LinkMissCached;

        // wasm fork (IKVM_INDY_DIRECT): LambdaMetafactory call sites linked to a direct target (ByteCodeHelper.
        // TryCreateDirectLambdaCallSite). Emitted is counted at compile time; the built/kept counters at link time, once
        // per bootstrap attempt; installed only where the link CAS was WON, which is the action. emitted > 0 with
        // installed == 0 means the sites were compiled for it and never linked directly -- read the kept-chain reasons.
        internal static int IndyEmitted;
        internal static int IndyBind;             // built: delegate bound straight to the spun class's get$Lambda
        internal static int IndyThunk;            // built: cast thunk calling get$Lambda (erased site signature)
        internal static int IndyCtor;             // built: thunk constructing the spun class (JDK 9+'s capturing shape)
        internal static int IndyConst;            // built: delegate returning the non-capturing lambda instance
        internal static int IndyRejNotConstant;   // kept the chain: the CallSite was not a ConstantCallSite
        internal static int IndyRejShape;         // kept the chain: target neither a static DirectMethodHandle nor a zero-argument constant
        internal static int IndyRejSig;           // kept the chain: a signature the direct target cannot express (packed arity, value types, ...)
        internal static int IndyFailed;           // kept the chain: building the direct target threw
        internal static int IndyInstalled;

        // wasm fork (IKVM_RECORD_UNLOADABLE): ObjectMethods.bootstrap sites (record toString / hashCode / equals) compiled
        // inline (compiler.ObjectMethods.cs), those of them with a component whose type was unloadable, and the declines by
        // reason -- a declined site runs the MethodHandle chain on every call. Compile-time counts; "other" is a method
        // name or type the intrinsic's switch does not take. Refusals before the component loop (a bootstrap argument of
        // the wrong kind, an unloadable or ghost record class, a getter that is not the record's own field) are not counted.
        internal const int RecordDeclineUnloadable = 0;
        internal const int RecordDeclineGhost = 1;
        internal const int RecordDeclineAccess = 2;
        internal const int RecordDeclineOther = 3;
        internal static int RecordInline;
        internal static int RecordInlineUnloadable;
        internal static readonly int[] RecordDeclined = new int[4];

        internal static bool NoteRecordInline(RuntimeJavaField[] fields)
        {
            var n = Interlocked.Increment(ref RecordInline);
            foreach (var f in fields)
            {
                if (f.FieldTypeWrapper.IsUnloadable)
                {
                    Interlocked.Increment(ref RecordInlineUnloadable);
                    break;
                }
            }
            if ((n & (n - 1)) == 0)
                ReportRecords();
            return true;
        }

        internal static bool NoteRecordDeclined(int reason)
        {
            var n = Interlocked.Increment(ref RecordDeclined[reason]);
            if ((n & (n - 1)) == 0)
                ReportRecords();
            return false;
        }

        internal static void ReportRecords()
        {
            if (Enabled == false)
                return;

            Console.WriteLine($"[IKVM records] inline={RecordInline} (with an unloadable component {RecordInlineUnloadable}) | declined: unloadable={RecordDeclined[RecordDeclineUnloadable]} ghost={RecordDeclined[RecordDeclineGhost]} access={RecordDeclined[RecordDeclineAccess]} other={RecordDeclined[RecordDeclineOther]} (IKVM_RECORD_UNLOADABLE={(JVM.RecordUnloadable ? 1 : 0)})");
        }

        internal static void NoteIndyInstalled()
        {
            var n = Interlocked.Increment(ref IndyInstalled);
            if (n == 1 || n % 500 == 0)
                ReportIndy();
        }

        internal static void ReportIndy()
        {
            if (Enabled == false)
                return;

            Console.WriteLine($"[IKVM indy] direct installed={IndyInstalled} built: bind={IndyBind} thunk={IndyThunk} ctor={IndyCtor} const={IndyConst} | chain kept: notConstant={IndyRejNotConstant} shape={IndyRejShape} sig={IndyRejSig} failed={IndyFailed} | lambda sites compiled={IndyEmitted} (IKVM_INDY_DIRECT={(JVM.IndyDirect ? 1 : 0)})"
                + $" | constant VarHandle sites compiled={VarHandleIntrinsics.Direct} kept={VarHandleIntrinsics.Kept} (IKVM_VH_DIRECT)"
                );
        }

        internal static int RejArity;             // more args than the delegate types cover
        internal static int RejExceptionHandlers; // only with IKVM_LAZY_SKIP_EH=1

        // The signature screen, SPLIT BY CAUSE. These were one bucket, and that hid the whole finding:
        // ghost/remapped/value types need real conversion at the delegate boundary, while an unloadable
        // merely erases to System.Object -- so the second is admissible (IKVM_LAZY_SIG) and the first is
        // not. Measured together as sig=5,583 on 2026-09-07; only the unloadable half is addressable.
        internal static int RejSigAwkward;        // ghost/ghost-array/remapped/non-primitive value type
        internal static int RejSigUnloadable;     // unloadable only, i.e. refused solely for lacking IKVM_LAZY_SIG

        // Recompile OUTCOMES. Counted here because the candidacy decision happens in FinishContext and the
        // action happens in ByteCodeHelper.BuildLazyBody: two files, and until now nothing asserted that the
        // populations agreed. A gate that accepts 4,945 methods and a recompiler that heals 2,000 of them is
        // not a contradiction, but it is only visible if both halves are counted.
        internal static int Gen2Clean;            // recompiled body verified to hold no __dynamic_* references
        internal static int Gen2UnexpectedDynamic;

        /// <summary>Surviving dynamic references tallied by OPCODE + whether the declaring type is still
        /// unloadable. "declTypeUnloadable=False" means the gate did its job and the MEMBER still failed to
        /// resolve -- a different bug from a declaring type the collector never saw.</summary>
        static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> unexpectedDynKinds =
            new System.Collections.Concurrent.ConcurrentDictionary<string, int>();

        internal static void RecordUnexpectedDynamic(string desc)
        {
            if (string.IsNullOrEmpty(desc))
                desc = "(none described)";
            // Key on the opcode and the unloadable flag, not the member name: the member is unbounded,
            // the shape is what decides the fix.
            var sp = desc.IndexOf(' ');
            var op = sp > 0 ? desc.Substring(0, sp) : desc;
            var unl = desc.Contains("declTypeUnloadable=True") ? "declUnloadable"
                    : desc.Contains("declTypeUnloadable=False") ? "declLOADED-memberFailed"
                    : "declNull";
            unexpectedDynKinds.AddOrUpdate($"{op}/{unl}", 1, (_, v) => v + 1);
        }

        internal static string UnexpectedDynamicSummary()
        {
            if (unexpectedDynKinds.IsEmpty) return "(none)";
            var parts = new System.Collections.Generic.List<string>();
            foreach (var kv in unexpectedDynKinds) parts.Add($"{kv.Key}={kv.Value}");
            parts.Sort();
            return string.Join("  ", parts);
        }// dependency extraction/linking defect; body is not installed
        internal static int Gen2CallerID;         // declined: the body needs a CallerID the baked type cannot supply
        internal static int DependencyWaits;      // generation-1 entries that ran before every dependency loaded
        internal static int MissingBakedSite;     // indy/MH site whose generation-1 bridge could not be found
        internal static int Gen2BakedLambdaSite;  // Gen2 selected Gen1's lambda bridge without reclassification

        // The two CallerID limbs, counted SEPARATELY. Phase 1a changed both at once and shipped with a
        // count for neither, so when it regressed the boot there was no way to say which limb ran -- the
        // decline counter only ever saw the `else` arm. An arm with no counter cannot be cleared OR
        // blamed. These paths are part of Gen2 correctness rather than separately configurable behavior.
        internal static int Gen2CallerIDReal;     // limb (a): took the InternalsVisibleTo arm, Ldtoken of the real type
        internal static int Gen2CallerIDReused;   // limb (b): constructed generation 1's already-baked nested CallerID
        internal static int Gen2CallerIDForeign;  // limb (b) REFUSED: the factory found did not belong to this type
        internal static int Gen2ScratchShared;   // a recompile scratch already carried another context's CallerID field

        // IN-PLACE outcomes. Split from the gen2 counters because the question they answer is different:
        // gen2* says whether the recompile produced a clean body, these say whether it got INSTALLED.
        internal static int InPlaceOk;            // body swapped, or swapped-before-first-transform
        internal static int InPlaceLate;          // runtime refused: already tiered up or already wasm-JITted
        internal static int InPlaceDeclined;      // we refused: no reparse, residual dynamic refs, or CallerID
        internal static int InPlaceFailed;
        /// <summary>Orphaned MethodBuilders given a stub body so one failed member cannot fail the whole
        /// batch at CreateType. Non-zero is the healthy reading: each one is a batch that survived.</summary>
        internal static int InPlaceStubbed;
        internal static int InPlaceStubFailed;

        /// <summary>In-place failures by exception type and phase. Bounded LOGGING (first 8) left 1,905 of
        /// 1,913 failures with no recorded reason at all (R276) -- a 47% failure rate that could not be
        /// attributed. A tally is O(1) per failure, covers every one of them, and is what turns "47% fail"
        /// into "47% fail, for these reasons".</summary>
        static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> inPlaceFailKinds =
            new System.Collections.Concurrent.ConcurrentDictionary<string, int>();

        internal static void RecordInPlaceFailure(string phase, System.Exception e)
        {
            // The message's leading token distinguishes causes that share a type -- a MissingMethodException
            // for a lazySite bridge is a different bug from one for an ordinary member.
            var msg = e.Message ?? "";
            var cut = msg.IndexOf(',');
            var head = cut > 0 ? msg.Substring(0, cut) : msg;
            if (head.Length > 40) head = head.Substring(0, 40);
            var site = msg.Contains("__<>lazySite$") ? " lazySite" : "";
            inPlaceFailKinds.AddOrUpdate($"{phase}/{e.GetType().Name}/{head}{site}", 1, (_, v) => v + 1);
        }

        internal static string InPlaceFailureSummary()
        {
            if (inPlaceFailKinds.IsEmpty)
                return "(none)";
            var parts = new System.Collections.Generic.List<string>();
            foreach (var kv in inPlaceFailKinds)
                parts.Add($"{kv.Key}={kv.Value}");
            parts.Sort();
            return string.Join("  ", parts);
        }        // threw, or the runtime rejected the shape
        internal static int InPlaceUnsupported;   // runtime cannot swap bodies at all (CoreCLR)
        internal static int InPlaceBatches;       // scratch types created, i.e. CreateType() calls paid
        internal static int InPlaceQueued;        // hooks that enqueued a method for a later batch
        internal static int InPlaceDeferrals;     // non-blocking quiet-window retries during class definition
        internal static int InPlaceForced;        // batches run after the bounded deferral deadline

        internal static bool Reject(ref int bucket)
        {
            Interlocked.Increment(ref bucket);
            Tick();
            return false;
        }

        internal static bool Accept()
        {
            Interlocked.Increment(ref Accepted);
            Tick();
            return true;
        }

        static void Tick()
        {
            // Report at the first evaluation and every thousand after: the first line proves the gate is
            // running at all, which is the thing that was silently false before.
            var n = Interlocked.Increment(ref Seen);
            if (n == 1 || n % 1000 == 0)
                Report();
        }

#if FIRST_PASS == false && IMPORTER == false && EXPORTER == false
        static string RelinkBackendSuffix() => RelinkBackend.Name == "none" ? "" : " backend=" + RelinkBackend.Name;
        static int AccessGrantsAdded() => AccessGrants.Granted;
#else
        static string RelinkBackendSuffix() => "";
        static int AccessGrantsAdded() => 0;
#endif

        internal static void Report()
        {
            if (Enabled == false)
                return;

            Console.WriteLine($"[IKVM lazybody] eval seen={Seen} accepted={Accepted} opOnly={OperandOnly} typeOnly={TypeOnly} fieldRetyped={FieldRetyped} (gen2 {FieldRetypedGen2}, memo {CastMemoSites}) returnRetyped={ReturnRetyped} argRetyped={ArgRetyped} instrUnchecked={InstrUnchecked} vstore=proven:{VStoreProven}/cast:{VStoreCast}/rt:{VStoreRuntime}/rtcalls:{VStoreRuntimeCalls}(nocache {VStoreRuntimeNoCache})/binder:{VStoreBinderCast}/decline:{VStoreBinderDecline}/readElided:{VStoreReadElided}/rtCross:{VStoreRtCross}/rtUnloaded:{VStoreRtUnloaded}(gen2 {VStoreRtUnloadedGen2}) argIfaceSkipped={ArgIfaceSkipped} nodynSig={NoDynSig} sigOnly={SigOnly} rej: shape={RejShape} nodyn={RejNoDynamic} arity={RejArity} sigAwkward={RejSigAwkward} sigUnloadable={RejSigUnloadable} eh={RejExceptionHandlers}");
            Console.WriteLine($"[IKVM privileged] direct={PrivilegedDirect} binder={PrivilegedBinder} (IKVM_PRIVILEGED_DIRECT={(JVM.PrivilegedDirect ? 1 : 0)}) accessGrants={AccessGrantsAdded()} (IKVM_ACCESS_GRANTS={(JVM.AccessGrants ? 1 : 0)}) | default_impl resolved={DefaultImplResolved} unresolved={DefaultImplUnresolved} byToken={DefaultImplByToken} (IKVM_LAZY_DEFAULT_IMPL={(JVM.LazyDefaultImpl ? 1 : 0)})");
            Console.WriteLine($"[IKVM lazybody] gen2 clean={Gen2Clean} unexpectedDynamic={Gen2UnexpectedDynamic} callerID={Gen2CallerID} depWaits={DependencyWaits} missingSite={MissingBakedSite} bakedLambda={Gen2BakedLambdaSite} cidReal={Gen2CallerIDReal} cidReused={Gen2CallerIDReused} cidForeign={Gen2CallerIDForeign} scratchShared={Gen2ScratchShared} slim={(JVM.LazySlim ? 1 : 0)} released={Released}");
            if (JVM.LazyInPlace)
                Console.WriteLine($"[IKVM lazybody] inplace ok={InPlaceOk} late={InPlaceLate} declined={InPlaceDeclined} failed={InPlaceFailed} unsupported={InPlaceUnsupported} queued={InPlaceQueued} batches={InPlaceBatches} deferrals={InPlaceDeferrals} forced={InPlaceForced}{RelinkBackendSuffix()}");
            if (JVM.LazySigLoadProbes > 0)
                Console.WriteLine($"[IKVM lazybody] sigload entries={SigLoadEntries} loaded={SigLoadLoaded} failed={SigLoadFailed} already={SigLoadAlready} deferred={SigLoadDeferred} (IKVM_LAZY_SIGLOAD={JVM.LazySigLoadProbes})");
            if (JVM.LazyPartialProbes > 0)
                Console.WriteLine($"[IKVM lazybody] partial queued={PartialQueued} accepted={PartialAccepted} refused={PartialRefused} leftoverPublished={LazyBodyRegistry.PartialLeftoverPublished()} (IKVM_LAZY_PARTIAL={JVM.LazyPartialProbes})");
            if (JVM.IndyDirect)
                ReportIndy();
            Console.WriteLine($"[IKVM lazybody] inplaceFail stubbed={InPlaceStubbed} stubFailed={InPlaceStubFailed} {InPlaceFailureSummary()}");
            Console.WriteLine($"[IKVM lazybody] unexpDyn {UnexpectedDynamicSummary()}");
#if !IMPORTER && !EXPORTER && !FIRST_PASS
            Console.WriteLine($"[IKVM classimage] defined={ClassImage.Defined} declared={ClassImage.Declared} loadedForClass={ClassImage.LoadedForClass} trusted={ClassImage.Trusted} missing={ClassImage.Missing} excluded={ClassImage.Excluded} rewritten={ClassImage.Rewritten} different={ClassImage.Different} conflicts={ClassImage.Conflicts}");
#endif
            Console.WriteLine($"[IKVM lazybody] noLoadBootstrapFinds={RuntimeClassLoader.NoLoadFoundInBootstrap} drainRefused finish={DrainFinishRefused} load={DrainLoadRefused} linkMiss searched={LinkMissSearched} cached={LinkMissCached}");
            Console.WriteLine($"[IKVM verifyloads] pairs={VerifyPairs} types={VerifyTypes} drains init={VerifyDrainInit} cctor={VerifyDrainCctor} reflect={VerifyDrainReflect} defined={VerifyLoadNew} failed={VerifyLoadFail} refused={VerifyDrainRefused} | resErr saved={ResErrSaved} hit={ResErrHit} | pendingNoLoad={PendingNoLoad} lmfBail={LmfLazyBail} vhBail={VhLazyBail} superIface={SuperIfaceTriggers} allocInit={AllocInit}");
        }

    }

}
