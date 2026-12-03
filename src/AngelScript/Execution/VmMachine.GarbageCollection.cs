namespace AngelScript.Execution;

internal sealed unsafe partial class VmMachine
{
    private bool automaticSweepActive, automaticSweepReady;
    private int automaticSweepDepth, automaticSweepPc, automaticSweepSite;
    private object? automaticSweepOwner, automaticSweepRelease;
    private nint automaticArrayRegistration, automaticArrayInitialValue;
    private uint automaticArrayStackWords;
    private AngelScript.Memory.VmHeap.GcNode automaticSweepNode;
    private ScriptModule[]? automaticSweepLeases;
    private int[]? automaticSweepImports;
    private bool automaticDetectorStep;
    private enum DetectorContinuation { None, Clear, Live, Destructor, ArrayClear, Member }
    private DetectorContinuation detectorContinuation;
    private object? detectorRelease;
    private bool detectorReleaseArray;
    private AngelScript.Memory.VmHeap.GcNode detectorNode;
    private Stack<(nint Value, AngelScript.Compilation.LinkedType Type, int Index)>? detectorMembers;
    private nint detectorClearSlot;

    // A registration resumes at the same instruction (or array continuation)
    // after the bounded new-object sweep. Allocations in destructors see the
    // heap's processing guard and register without recursively collecting.
    private bool NeedsAutomaticSweepForHost(AngelScript.Compilation.LinkedFunction function) =>
        function.Image.System is { Kind: 2, Id: 18 } &&
        VmState.Read<nint>(State.StackPointer) != 0 && VmState.Read<nint>(State.StackPointer + 2) != 0;

    private bool DeferForAutomaticSweep(int site, object? owner = null)
    {
        if (automaticSweepReady && automaticSweepDepth == frames.Count &&
            automaticSweepSite == site && ReferenceEquals(automaticSweepOwner, owner) &&
            automaticSweepPc == State.Pc)
        {
            automaticSweepReady = false;
            automaticSweepOwner = null;
            return false;
        }
        var heap = State.Image.Heap;
        if (!heap.BeginAutomaticSweep()) return false;
        try
        {
            automaticSweepLeases = engine?.BeginCollection();
            automaticSweepImports = importTargets;
            if (engine != null) importTargets = engine.CaptureCollectionImports(State.Image, importTargets);
            automaticSweepDepth = frames.Count;
            automaticSweepPc = State.Pc;
            automaticSweepSite = site;
            automaticSweepOwner = owner;
            automaticDetectorStep = heap.OldGcNodes.Count != 0;
            automaticSweepActive = true;
            return true;
        }
        catch
        {
            if (automaticSweepLeases != null) engine!.EndCollection(automaticSweepLeases);
            automaticSweepLeases = null;
            automaticSweepImports = null;
            heap.EndAutomaticSweep();
            throw;
        }
    }

    private void EndAutomaticSweep(bool resumeRegistration)
    {
        State.Image.Heap.EndAutomaticSweep();
        automaticDetectorStep = false;
        automaticSweepActive = false;
        automaticSweepReady = resumeRegistration;
        automaticSweepRelease = null;
        if (automaticSweepImports != null) importTargets = automaticSweepImports;
        automaticSweepImports = null;
        var leases = automaticSweepLeases;
        automaticSweepLeases = null;
        if (State.Image.Heap.Detector.Candidates.Count == 0) engine?.ReleaseDetectorLeases();
        if (leases != null) engine!.EndCollection(leases);
    }

    // False means that release work must be serviced before another bytecode
    // instruction. A destructor frame above the initiating frame may execute.
    private bool ProcessAutomaticSweep()
    {
        if (!automaticSweepActive || frames.Count > automaticSweepDepth) return true;
        var heap = State.Image.Heap;
        if (automaticDetectorStep)
        {
            if (!ProcessIncrementalDetector()) return false;
            automaticDetectorStep = false;
        }
        if (automaticSweepRelease != null)
        {
            bool pending = automaticSweepNode.Kind == 2 ? ArrayReleasePending(automaticSweepRelease) :
                ArrayElementReleasePending(automaticSweepRelease);
            if (pending) return false;
            heap.CompleteAutomaticSweepNode(automaticSweepNode, heap.IsGcNodeRegistered(automaticSweepNode), true);
            automaticSweepRelease = null;
        }
        while (heap.TryGetAutomaticSweepNode(out var node))
        {
            bool collectorOnly = node.Kind switch
            {
                0 => heap.ReferenceCount(node.Value) == 1,
                1 => heap.DelegateReferenceCount(node.Value) == 1,
                _ => arrays!.CanSweepCollectorReference(node.Value)
            };
            if (!collectorOnly)
            {
                heap.CompleteAutomaticSweepNode(node, true, false);
                continue;
            }
            automaticSweepNode = node;
            if (node.Kind == 2) automaticSweepRelease = BeginArrayCollectorRelease(node.Value);
            else if (node.Kind == 1) automaticSweepRelease = BeginArrayElementRelease(node.Value, true);
            else
            {
                var completion = new ReleaseCompletion();
                automaticSweepRelease = completion;
                objectReleaseStack.Add(new ReleaseFrame(node.Value, 0, 0, false, -2, 0, 0, 0, 0, 0,
                    CollectorRelease: true, Completion: completion));
            }
            return false;
        }
        nint array = automaticArrayRegistration;
        automaticArrayRegistration = 0;
        EndAutomaticSweep(array == 0);
        if (array != 0)
        {
            try
            {
                arrays!.CompleteVmConstruction(array);
                arrays.InitializeFactoryValue(array, automaticArrayInitialValue);
            }
            catch
            {
                arrays!.Release(array);
                if (State.ObjectRegister == array) { State.ObjectRegister = 0; State.ObjectTypeId = 0; }
                throw;
            }
            finally
            {
                automaticArrayInitialValue = 0;
                State.StackPointer += automaticArrayStackWords;
                automaticArrayStackWords = 0;
            }
        }
        return false;
    }

    private void RequireTypedGcValue(AngelScript.Compilation.LinkedType type)
    {
        int enumerate = type.Image.Behaviours[13], release = type.Image.Behaviours[14];
        // Property metadata describes the built-in script-object behaviors;
        // an arbitrary host GC callback may own edges absent from those fields.
        if (enumerate < 0 || release < 0 ||
            State.Image.GetEngineFunction(enumerate).Image.System is not { Kind: 2, Id: 9 } ||
            State.Image.GetEngineFunction(release).Image.System is not { Kind: 2, Id: 10 })
            throw new InvalidDataException($"GC value behavior is not available for {type.Image.Name}.");
    }

    // Traverse only declared member types. A GC value member lives in its
    // containing allocation (or behind an exported reference slot), so its
    // references belong to that containing GC node, not to a new node.
    private void VisitGcMembers(nint value, AngelScript.Compilation.LinkedType type,
        Action<nint, AngelScript.Compilation.LinkedType, bool> visit)
    {
        var work = new Stack<(nint Value, AngelScript.Compilation.LinkedType Type, int Index)>();
        work.Push((value, type, 0));
        while (work.Count != 0)
        {
            var item = work.Pop();
            if (item.Index == item.Type.Image.Properties.Length) continue;
            work.Push((item.Value, item.Type, item.Index + 1));
            int dense = item.Type.PropertyTypes[item.Index];
            if (dense == 0) continue;
            var property = item.Type.Image.Properties[item.Index];
            var member = State.Image.DenseTypes[dense] ?? throw new InvalidDataException("Invalid collected member type.");
            nint slot = item.Value + property.Offset;
            bool handle = (property.Type.Flags & 4) != 0 || (property.Type.Id & 0x40000000) != 0;
            if (!handle && member.Image.Category != 4 && (member.Image.Flags & 6u) == 6u)
            {
                RequireTypedGcValue(member);
                nint nested = (property.Type.Flags & 1) != 0 ? VmState.Read<nint>((void*)slot) : slot;
                if (nested != 0) work.Push((nested, member, 0));
                continue;
            }
            if (member.Image.Category == 4 || handle || (property.Type.Flags & 1) != 0 || (member.Image.Flags & 1u) != 0)
                visit(slot, member, handle);
        }
    }

    private bool DetectorFlag(AngelScript.Memory.VmHeap.GcNode node) => node.Kind == 2
        ? arrays!.GetGcFlag(node.Value) : State.Image.Heap.GetGcFlag(node);

    private void RetainDetectorNode(AngelScript.Memory.VmHeap.GcNode node)
    {
        engine?.EnsureDetectorLeases();
        var heap = State.Image.Heap;
        if (node.Kind == 0) heap.AddReference(node.Value);
        else if (node.Kind == 1) heap.AddDelegateReference(node.Value);
        else arrays!.AddRef(node.Value);
        if (node.Kind == 2) arrays!.SetGcFlag(node.Value);
        else heap.SetGcFlag(node);
    }

    private object ReleaseDetectorNode(AngelScript.Memory.VmHeap.GcNode node)
    {
        detectorReleaseArray = node.Kind == 2;
        if (node.Kind == 2) return BeginArrayRelease(node.Value);
        if (node.Kind == 1) return BeginArrayElementRelease(node.Value, true);
        var completion = new ReleaseCompletion();
        ReleaseScriptObject(node.Value, completion: completion);
        return completion;
    }

    // EnumReferences is one native detector step, even for a large object.
    private void EnumerateDetectorReferences(AngelScript.Memory.VmHeap.GcNode node, Action<nint> visit)
    {
        var heap = State.Image.Heap;
        void Member(nint slot, AngelScript.Compilation.LinkedType member, bool handle)
        {
            if ((member.Image.Flags & 0x40001u) == 0x40001u) return;
            nint child = VmState.Read<nint>((void*)slot);
            if (child == 0) return;
            if (member.Image.Category == 4)
            {
                ValidateFunctionCell(child);
                if (!heap.TryGetDelegate(child, out _, out _)) return;
            }
            visit(child);
        }
        if (node.Kind == 0)
        {
            var type = State.Image.DenseTypes[heap.ScriptType(node.Value)] ?? throw new InvalidDataException("Invalid collected object type.");
            VisitGcMembers(node.Value, type, Member);
        }
        else if (node.Kind == 1)
        {
            if (!heap.TryGetDelegate(node.Value, out _, out nint receiver)) throw new InvalidDataException("Invalid collected delegate.");
            if (receiver != 0) visit(receiver);
        }
        else
        {
            var storage = arrays!.GetGcStorage(node.Value);
            int id = storage.ElementType.TypeId;
            AngelScript.Compilation.LinkedType? element = null;
            if ((id & 0x1c000000) != 0)
            {
                int dense = VmState.Read<int>((void*)State.Image.GetEngineTypeCell(id & ~0x60000000));
                element = State.Image.DenseTypes[dense] ?? throw new InvalidDataException("Invalid collected array subtype.");
            }
            bool valueGc = element != null && (id & 0x40000000) == 0 && (element.Image.Flags & 6u) == 6u;
            if (valueGc) RequireTypedGcValue(element!);
            if (!storage.ElementType.TraceReferences && !valueGc) return;
            for (uint i = 0; i < storage.Length; ++i)
            {
                nint child = storage.ReferenceAt(i);
                if (child == 0) continue;
                if (valueGc) VisitGcMembers(child, element!, Member);
                else if (element?.Image.Category == 4 && !heap.TryGetDelegate(child, out _, out _)) ValidateFunctionCell(child);
                else visit(child);
            }
        }
    }

    // Completes one IdentifyGarbageWithCyclicRefs step. Work initiated by the
    // step is resumed by the regular VM release and destructor continuations.
    private bool ProcessIncrementalDetector()
    {
        var heap = State.Image.Heap;
        var detector = heap.Detector;
        if (detectorRelease != null)
        {
            if (detectorReleaseArray ? ArrayReleasePending(detectorRelease) : ArrayElementReleasePending(detectorRelease)) return false;
            detectorRelease = null;
            if (detectorClearSlot != 0)
            {
                VmState.Write((void*)detectorClearSlot, (nint)0);
                detectorClearSlot = 0;
            }
        }
        if (detectorContinuation != DetectorContinuation.None)
        {
            var continuation = detectorContinuation;
            detectorContinuation = DetectorContinuation.None;
            if (continuation == DetectorContinuation.Live)
                EnumerateDetectorReferences(detectorNode, child =>
                {
                    if (detector.Candidates.TryGetValue(child, out var target)) detector.Live.Add(target.Node);
                });
            if (continuation is DetectorContinuation.Destructor or DetectorContinuation.Member)
                return ContinueDetectorMembers();
            return true;
        }
        for (;;)
        {
            switch (detector.Stage)
            {
                case AngelScript.Memory.VmHeap.GcDetectorStage.Clear:
                    while (detector.Cursor < detector.Order.Count)
                    {
                        var node = detector.Order[detector.Cursor++];
                        if (!detector.Candidates.Remove(node.Value)) continue;
                        detectorNode = node;
                        detectorContinuation = DetectorContinuation.Clear;
                        detectorRelease = ReleaseDetectorNode(node);
                        return false;
                    }
                    detector.Order.Clear(); detector.Live.Clear(); detector.Cursor = 0;
                    detector.Stage = AngelScript.Memory.VmHeap.GcDetectorStage.Build;
                    continue;
                case AngelScript.Memory.VmHeap.GcDetectorStage.Build:
                    if (detector.Cursor < heap.OldGcNodes.Count)
                    {
                        var node = heap.OldGcNodes[detector.Cursor++];
                        int count = node.Kind switch
                        {
                            0 => heap.ReferenceCount(node.Value),
                            1 => heap.DelegateReferenceCount(node.Value),
                            _ => checked((int)arrays!.GetGcReferenceCount(node.Value))
                        };
                        if (count > 1)
                        {
                            RetainDetectorNode(node);
                            detector.Candidates.Add(node.Value, new AngelScript.Memory.VmHeap.GcCandidate(node, count - 1));
                            int lower = 0, upper = detector.Order.Count;
                            while (lower < upper)
                            {
                                int middle = lower + (upper - lower) / 2;
                                if ((nuint)detector.Order[middle].Value < (nuint)node.Value) lower = middle + 1;
                                else upper = middle;
                            }
                            detector.Order.Insert(lower, node);
                        }
                        return true;
                    }
                    detector.Cursor = 0;
                    detector.Stage = AngelScript.Memory.VmHeap.GcDetectorStage.Count;
                    continue;
                case AngelScript.Memory.VmHeap.GcDetectorStage.Count:
                    if (detector.Cursor < detector.Order.Count)
                    {
                        var node = detector.Order[detector.Cursor++];
                        if (DetectorFlag(node)) EnumerateDetectorReferences(node, child =>
                        {
                            if (detector.Candidates.TryGetValue(child, out var candidate))
                            {
                                --candidate.Count;
                                detector.Candidates[child] = candidate;
                            }
                        });
                        return true;
                    }
                    detector.Live.Clear(); detector.Cursor = 0;
                    detector.Stage = AngelScript.Memory.VmHeap.GcDetectorStage.FindLive;
                    continue;
                case AngelScript.Memory.VmHeap.GcDetectorStage.FindLive:
                    while (detector.Cursor < detector.Order.Count)
                    {
                        var node = detector.Order[detector.Cursor++];
                        if (!detector.Candidates.TryGetValue(node.Value, out var candidate)) continue;
                        if (!DetectorFlag(node) || candidate.Count > 0) detector.Live.Add(node);
                        return true;
                    }
                    detector.Stage = AngelScript.Memory.VmHeap.GcDetectorStage.PropagateLive;
                    continue;
                case AngelScript.Memory.VmHeap.GcDetectorStage.PropagateLive:
                    if (detector.Live.Count != 0)
                    {
                        int last = detector.Live.Count - 1;
                        var node = detector.Live[last]; detector.Live.RemoveAt(last);
                        if (detector.Candidates.Remove(node.Value))
                        {
                            detectorNode = node;
                            detectorContinuation = DetectorContinuation.Live;
                            detectorRelease = ReleaseDetectorNode(node);
                            return false;
                        }
                        return true;
                    }
                    detector.Cursor = 0;
                    detector.Stage = AngelScript.Memory.VmHeap.GcDetectorStage.Verify;
                    continue;
                case AngelScript.Memory.VmHeap.GcDetectorStage.Verify:
                    while (detector.Cursor < detector.Order.Count)
                    {
                        var node = detector.Order[detector.Cursor++];
                        if (!detector.Candidates.ContainsKey(node.Value)) continue;
                        if (!DetectorFlag(node))
                        {
                            detector.Live.Clear(); detector.Cursor = 0;
                            detector.Stage = AngelScript.Memory.VmHeap.GcDetectorStage.FindLive;
                        }
                        return true;
                    }
                    detector.Cursor = 0; detector.HadGarbage = false;
                    detector.Stage = AngelScript.Memory.VmHeap.GcDetectorStage.Break;
                    continue;
                case AngelScript.Memory.VmHeap.GcDetectorStage.Break:
                    while (detector.Cursor < detector.Order.Count)
                    {
                        var node = detector.Order[detector.Cursor++];
                        if (!detector.Candidates.ContainsKey(node.Value)) continue;
                        detector.HadGarbage = true;
                        detectorNode = node;
                        if (node.Kind == 2)
                        {
                            detectorContinuation = DetectorContinuation.ArrayClear;
                            detectorReleaseArray = true;
                            detectorRelease = BeginArrayClear(node.Value);
                            return false;
                        }
                        if (node.Kind == 1)
                        {
                            nint receiver = heap.DetachDelegateReceiver(node.Value);
                            if (receiver == 0) return true;
                            detectorContinuation = DetectorContinuation.Clear;
                            detectorReleaseArray = false;
                            var completion = new ReleaseCompletion();
                            detectorRelease = completion;
                            ReleaseScriptObject(receiver, completion: completion);
                            return false;
                        }
                        detectorMembers = null;
                        if (heap.BeginDestructor(node.Value))
                        {
                            objectReleaseStack.Add(new ReleaseFrame(node.Value, 0, 0, false, -3, heap.ScriptType(node.Value), 0, 0, 0, 0, true));
                            detectorContinuation = DetectorContinuation.Destructor;
                            return false;
                        }
                        return ContinueDetectorMembers();
                    }
                    detector.Stage = AngelScript.Memory.VmHeap.GcDetectorStage.Clear;
                    detector.Cursor = 0;
                    return true;
                default: throw new InvalidOperationException("Invalid incremental GC detector state.");
            }
        }
    }

    private bool ContinueDetectorMembers()
    {
        if (detectorMembers == null)
        {
            var type = State.Image.DenseTypes[State.Image.Heap.ScriptType(detectorNode.Value)] ?? throw new InvalidDataException("Invalid collected object type.");
            detectorMembers = new();
            detectorMembers.Push((detectorNode.Value, type, 0));
        }
        while (detectorMembers.Count != 0)
        {
            var item = detectorMembers.Pop();
            if (item.Index == item.Type.Image.Properties.Length) continue;
            detectorMembers.Push((item.Value, item.Type, item.Index + 1));
            int dense = item.Type.PropertyTypes[item.Index];
            if (dense == 0) continue;
            var property = item.Type.Image.Properties[item.Index];
            var member = State.Image.DenseTypes[dense] ?? throw new InvalidDataException("Invalid collected member type.");
            nint slot = item.Value + property.Offset;
            bool handle = (property.Type.Flags & 4) != 0 || (property.Type.Id & 0x40000000) != 0;
            if (!handle && member.Image.Category != 4 && (member.Image.Flags & 6u) == 6u)
            {
                RequireTypedGcValue(member);
                nint nested = (property.Type.Flags & 1) != 0 ? VmState.Read<nint>((void*)slot) : slot;
                if (nested != 0) detectorMembers.Push((nested, member, 0));
                continue;
            }
            if (member.Image.Category != 4 && !handle) continue;
            nint child = VmState.Read<nint>((void*)slot);
            if (child == 0) continue;
            if (member.Image.Category == 4)
            {
                detectorClearSlot = slot;
                detectorReleaseArray = false;
                detectorRelease = BeginArrayElementRelease(child, true);
            }
            else if (member.Image.Name == "array" && member.Image.Namespace.Length == 0)
            {
                detectorClearSlot = slot;
                detectorReleaseArray = true;
                detectorRelease = BeginArrayRelease(child);
            }
            else if ((member.Image.Flags & 0x40001u) == 0x40001u)
            {
                VmState.Write((void*)slot, (nint)0);
                continue;
            }
            else
            {
                if ((member.Image.Flags & 0x200000u) == 0)
                    throw new InvalidDataException($"Object member cleanup is not available for {member.Image.Name}.");
                var completion = new ReleaseCompletion();
                detectorReleaseArray = false;
                detectorRelease = completion;
                ReleaseScriptObject(child, slot, completion: completion);
            }
            detectorContinuation = DetectorContinuation.Member;
            return false;
        }
        detectorMembers = null;
        return true;
    }

    // Trial deletion counts only metadata-declared strong edges. The collector
    // keeps each candidate alive until all cyclic edges have been detached.
    internal void CollectCycles()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Volatile.Read(ref executing) != 0)
            throw new InvalidOperationException("Cannot collect while the context is executing.");
        var heap = State.Image.Heap;
        if (!heap.BeginCollection()) return;
        ScriptModule[]? leases = null;
        try
        {
            if (engine != null) leases = engine.BeginCollection();
            DrainObjectReleases();
            // Collector destructors use a separate VM frame stack, without changing
            // a suspended context's registers, requests, or exception state.
            using var collector = new VmMachine(State.Image, State.Function, maxStackBytes, maxCallDepth, hostBindings, strings, arrays, dispatchMode, engine);
            collector.SetImportTargets(engine?.CaptureCollectionImports(State.Image, importTargets) ?? importTargets);
            collector.Prepare(State.Function);
            if (collector.State.SegmentIndex < 0)
                throw new InvalidOperationException("Unable to prepare the cycle collector context.");
            collector.State.Status = VmRunStatus.Finished;
            collector.CollectCyclesCore();
        }
        finally
        {
            heap.EndCollection();
            if (heap.Detector.Candidates.Count == 0) engine?.ReleaseDetectorLeases();
            if (leases != null) engine!.EndCollection(leases);
        }
    }

    private void SweepCollectorReferences()
    {
        var heap = State.Image.Heap;
        bool swept;
        do
        {
            swept = false;
            for (int i = 0; i < heap.OldGcNodes.Count;)
            {
                var item = heap.OldGcNodes[i];
                bool ready = item.Kind switch
                {
                    0 => heap.ReferenceCount(item.Value) == 1,
                    1 => heap.DelegateReferenceCount(item.Value) == 1,
                    _ => arrays!.CanSweepCollectorReference(item.Value)
                };
                if (!ready) { ++i; continue; }
                int previousCount = heap.OldGcNodes.Count;
                if (item.Kind == 0) ReleaseCollectorReference(item.Value);
                else if (item.Kind == 1)
                {
                    ReleaseFunctionReference(item.Value);
                    DrainObjectReleases();
                }
                else
                {
                    BeginArrayCollectorRelease(item.Value);
                    DrainObjectReleases();
                }
                if (heap.OldGcNodes.Count == previousCount) ++i; // Resurrected.
                else swept = true; // Removal swaps the last old node into this slot.
            }
        } while (swept);
    }

    private void CollectCyclesCore()
    {
        var heap = State.Image.Heap;
        // A full native collection promotes once. Objects allocated by a
        // destructor remain new and cannot be detected or swept in this call.
        heap.PromoteGcNodes();
        // Full collection restarts detection at clearCounters_init. Its map
        // references belong to the heap, not to the VM that created them.
        foreach (var node in heap.Detector.Order)
        {
            if (!heap.Detector.Candidates.Remove(node.Value)) continue;
            ReleaseDetectorNode(node);
            DrainObjectReleases();
        }
        heap.ResetDetector();
        int previousCount;
        do
        {
            previousCount = heap.OldGcNodes.Count;
            DetectOldCycles();
            SweepCollectorReferences();
        } while (heap.OldGcNodes.Count != previousCount);
    }

    private void DetectOldCycles()
    {
        var heap = State.Image.Heap;
        var objects = new List<nint>();
        var delegates = new List<nint>();
        var oldArrays = new HashSet<nint>();
        foreach (var node in heap.OldGcNodes)
            if (node.Kind == 0 && heap.ReferenceCount(node.Value) > 1) objects.Add(node.Value);
            else if (node.Kind == 1 && heap.DelegateReferenceCount(node.Value) > 1) delegates.Add(node.Value);
            else if (node.Kind == 2) oldArrays.Add(node.Value);
        var arrayNodes = (arrays?.Snapshot() ?? []).Where(a => oldArrays.Contains(a.Handle) && a.References > 1).ToList();
        int objectCount = objects.Count;
        int arrayBase = checked(objectCount + delegates.Count);
        int nodeCount = checked(arrayBase + arrayNodes.Count);
        var indexes = new Dictionary<nint, int>(nodeCount);
        var counts = new int[nodeCount];
        var edges = new List<(int Target, int Next)>();
        var heads = new int[nodeCount];
        Array.Fill(heads, -1);
        for (int i = 0; i < objectCount; ++i)
        {
            indexes.Add(objects[i], i);
            counts[i] = heap.ReferenceCount(objects[i]) - 1;
        }
        for (int i = 0; i < delegates.Count; ++i)
        {
            indexes.Add(delegates[i], objectCount + i);
            counts[objectCount + i] = heap.DelegateReferenceCount(delegates[i]) - 1;
        }
        for (int i = 0; i < arrayNodes.Count; ++i)
        {
            indexes.Add(arrayNodes[i].Handle, arrayBase + i);
            counts[arrayBase + i] = checked((int)arrayNodes[i].References - 1);
        }
        void AddEdge(int source, nint targetValue)
        {
            // References to new or non-GC objects are outside this detection
            // map, exactly as in the native collector.
            if (!indexes.TryGetValue(targetValue, out int target)) return;
            edges.Add((target, heads[source]));
            heads[source] = edges.Count - 1;
            --counts[target];
        }
        for (int i = 0; i < delegates.Count; ++i)
        {
            if (!heap.TryGetDelegate(delegates[i], out _, out nint receiver))
                throw new InvalidDataException("Invalid collected delegate.");
            if (receiver != 0) AddEdge(objectCount + i, receiver);
        }
        for (int i = 0; i < arrayNodes.Count; ++i)
        {
            var storage = arrayNodes[i].Storage;
            int id = storage.ElementType.TypeId;
            AngelScript.Compilation.LinkedType? element = null;
            if ((id & 0x1c000000) != 0)
            {
                int dense = VmState.Read<int>((void*)State.Image.GetEngineTypeCell(id & ~0x60000000));
                element = State.Image.DenseTypes[dense] ?? throw new InvalidDataException("Invalid collected array subtype.");
            }
            bool valueGc = element != null && (id & 0x40000000) == 0 && (element.Image.Flags & 6u) == 6u;
            if (valueGc) RequireTypedGcValue(element!);
            if (!storage.ElementType.TraceReferences && !valueGc) continue;
            int source = arrayBase + i;
            for (uint p = 0; p < storage.Length; ++p)
            {
                nint child = storage.ReferenceAt(p);
                if (child == 0) continue;
                if (valueGc)
                    VisitGcMembers(child, element!, (slot, member, _) => AddMemberEdge(source, slot, member));
                else if (element?.Image.Category == 4 && !heap.TryGetDelegate(child, out _, out _)) ValidateFunctionCell(child);
                else AddEdge(source, child);
            }
        }
        void AddMemberEdge(int source, nint slot, AngelScript.Compilation.LinkedType member)
        {
            if ((member.Image.Flags & 0x40001u) == 0x40001u) return;
            nint child = VmState.Read<nint>((void*)slot);
            if (child == 0) return;
            if (member.Image.Category == 4)
            {
                ValidateFunctionCell(child);
                if (!heap.TryGetDelegate(child, out _, out _)) return;
            }
            AddEdge(source, child);
        }
        for (int i = 0; i < objectCount; ++i)
        {
            var type = State.Image.DenseTypes[heap.ScriptType(objects[i])] ?? throw new InvalidDataException("Invalid collected object type.");
            int source = i;
            VisitGcMembers(objects[i], type, (slot, member, _) => AddMemberEdge(source, slot, member));
        }
        var live = new bool[nodeCount];
        var work = new Stack<int>();
        for (int i = 0; i < counts.Length; ++i)
        {
            if (counts[i] < 0) throw new InvalidDataException("Invalid object reference count.");
            if (counts[i] > 0) { live[i] = true; work.Push(i); }
        }
        while (work.Count != 0)
        {
            int source = work.Pop();
            for (int next = heads[source]; next >= 0; next = edges[next].Next)
            {
                int target = edges[next].Target;
                if (!live[target]) { live[target] = true; work.Push(target); }
            }
        }
        // Native's detection map is ordered by object address across all GC
        // kinds, not by allocation order or by the kind of object.
        var dead = new List<(nuint Address, int Index)>();
        for (int i = 0; i < objects.Count; ++i)
            if (!live[i]) dead.Add(((nuint)objects[i], i));
        for (int i = 0; i < delegates.Count; ++i)
            if (!live[objectCount + i]) dead.Add(((nuint)delegates[i], objectCount + i));
        for (int i = 0; i < arrayNodes.Count; ++i)
            if (!live[arrayBase + i]) dead.Add(((nuint)arrayNodes[i].Handle, arrayBase + i));
        dead.Sort(static (a, b) => a.Address.CompareTo(b.Address));
        // The native collector retains every candidate while invoking script
        // destructors. A destructor may mutate the graph or resurrect an object,
        // so never use the earlier edge snapshot to clear its members.
        objectReleaseStack.EnsureCapacity(objects.Count);
        for (int i = 0; i < objects.Count; ++i)
            if (!live[i]) heap.AddReference(objects[i]);
        for (int i = 0; i < delegates.Count; ++i)
            if (!live[objectCount + i]) heap.AddDelegateReference(delegates[i]);
        for (int i = 0; i < arrayNodes.Count; ++i)
            if (!live[arrayBase + i]) arrays!.AddRef(arrayNodes[i].Handle);
        try
        {
            foreach (var node in dead)
            {
                int i = node.Index;
                if (i >= arrayBase)
                {
                    BeginArrayClear(arrayNodes[i - arrayBase].Handle);
                    DrainObjectReleases();
                    continue;
                }
                if (i >= objectCount)
                {
                    nint receiver = heap.DetachDelegateReceiver(delegates[i - objectCount]);
                    if (receiver != 0) { ReleaseScriptObject(receiver); DrainObjectReleases(); }
                    continue;
                }
                nint value = objects[i];
                RunCollectedDestructor(value);
                var type = State.Image.DenseTypes[heap.ScriptType(value)]!;
                // Native ReleaseAllHandles descends into GC value members, but
                // leaves ordinary value objects intact on resurrected objects.
                VisitGcMembers(value, type, (slot, member, handle) =>
                {
                    if (member.Image.Category == 4)
                    {
                        nint function = VmState.Read<nint>((void*)slot);
                        VmState.Write((void*)slot, (nint)0);
                        if (function != 0) { ReleaseFunctionReference(function); DrainObjectReleases(); }
                        return;
                    }
                    if (!handle) return;
                    nint child = VmState.Read<nint>((void*)slot);
                    if (child == 0) return;
                    if (member.Image.Name == "array" && member.Image.Namespace.Length == 0)
                    {
                        VmState.Write((void*)slot, (nint)0);
                        BeginArrayRelease(child);
                    }
                    else if ((member.Image.Flags & 0x40001u) == 0x40001u)
                        VmState.Write((void*)slot, (nint)0);
                    else
                    {
                        if ((member.Image.Flags & 0x200000u) == 0)
                            throw new InvalidDataException($"Object member cleanup is not available for {member.Image.Name}.");
                        ReleaseScriptObject(child, slot);
                    }
                    DrainObjectReleases();
                });
            }
        }
        finally
        {
            foreach (var node in dead)
            {
                int i = node.Index;
                if (i < objectCount) ReleaseScriptObject(objects[i]);
                else if (i < arrayBase) ReleaseFunctionReference(delegates[i - objectCount]);
                else BeginArrayRelease(arrayNodes[i - arrayBase].Handle);
                DrainObjectReleases();
            }
        }
    }
}
