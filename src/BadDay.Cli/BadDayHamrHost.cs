using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using BadDay.Core;
using BadDay.Ymir;
using GameCult.Einherjar;
using GameCult.Hamr;
using Lodur;
using Ymir.Box3D;

namespace BadDay.Cli;

/// <summary>
/// Headless <see cref="IHamrHost"/> + <see cref="IHamrRichTelemetryHost"/> + <see cref="IEinheri"/>
/// adapter over a single-owner <see cref="SandboxSession"/>.
/// </summary>
public sealed class BadDayHamrHost : IHamrHost, IHamrRichTelemetryHost, IEinheri, IDisposable
{
    private const int EventScratchSize = 32;
    private const float DefaultStiffness = SandboxSession.DefaultGrabStiffness;
    private const float DefaultDamping = SandboxSession.DefaultGrabDamping;

    private static readonly JsonSerializerOptions AsciiCompactJsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.Default,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private enum FellaLifeState
    {
        Alive = 0,
        Dead = 1,
    }

    private enum FellaRestraintState
    {
        Restrained = 0,
        Free = 1,
    }

    private enum SimPlayState
    {
        Playing = 0,
        NotPlaying = 1,
    }

    private enum FellaAffordance
    {
        PokeFella,
        WoundFella,
        InjectPainkiller,
        InjectHorny,
        InjectClotting,
        GrabFella,
        ReleaseRestraints,
        Sit,
        SetFellaBrain,
        FreezeFella,
        UnfreezeFella,
        InspectFella,
        SelectFella,
    }

    private enum PropAffordance
    {
        PokeProp,
        GrabProp,
        FreezeProp,
        UnfreezeProp,
        SetPropTransform,
        SetPropSize,
        InspectProp,
        SelectProp,
    }

    private enum PainBoxAffordance
    {
        ConfigurePainBox,
        MovePainBox,
        InspectPainBox,
        SelectPainBox,
    }

    private enum EmitterAffordance
    {
        ConfigureEmitter,
        MoveEmitter,
        InspectEmitter,
        SelectEmitter,
    }

    private readonly SandboxSession _session;
    private readonly bool _ownsSession;
    private readonly ulong _seed;
    private string _sceneName;

    private readonly SmartObjectOntology _ontology;
    private readonly SmartObjectArchetype<FellaAffordance> _fellaArchetype;
    private readonly SmartObjectArchetype<PropAffordance> _propArchetype;
    private readonly SmartObjectArchetype<PainBoxAffordance> _painBoxArchetype;
    private readonly SmartObjectArchetype<EmitterAffordance> _emitterArchetype;
    private readonly StateVar<FellaLifeState> _fellaLifeVar;
    private readonly StateVar<FellaRestraintState> _fellaRestraintVar;
    private readonly StateVar<SimPlayState> _fellaSimVar;

    private readonly Dictionary<string, ulong> _entityToHandle = new(StringComparer.Ordinal);
    private readonly Dictionary<ulong, string> _handleToEntity = new();
    private readonly HashSet<ulong> _lastObservedHandles = new();
    private ulong _nextHandle = 1;

    private readonly List<EinheriContact> _contactScratch = new(32);
    private readonly List<HamrCollisionEvent> _pendingCollisions = new(16);
    private readonly List<string> _pendingEvents = new(32);
    private readonly List<HamrDigestEventDto> _pendingStructuredEvents = new(32);
    private readonly SandboxEvent[] _sandboxEventScratch = new SandboxEvent[EventScratchSize];
    private readonly SandboxImpactEvent[] _sandboxImpactScratch = new SandboxImpactEvent[EventScratchSize];

    private Vector3 _operatorPos;
    private Vector3 _operatorVelocity;
    private EinheriExecutionFeedback _lastFeedback = EinheriExecutionFeedback.None;
    private string? _selectedEntityId;
    private string? _grabEntityId;
    private BdsActionResultDto? _lastActionResult;

    private bool _harnessPaused = true;
    private bool _bdsStateDirty = true;
    private bool _modeNotPlayEmitted;
    private bool _disposed;

    public bool QuitRequested { get; private set; }
    public int QuitExitCode { get; private set; }
    public SandboxSession Session => _session;
    public bool HarnessPaused => _harnessPaused;

    public IEinheri Actor => this;
    public SmartObjectOntology? Ontology => _ontology;
    public EinheriCapabilities Capabilities =>
        EinheriCapabilities.Move | EinheriCapabilities.InteractObjective | EinheriCapabilities.RawOverride;
    public IEinheriMotionModel? MotionModel => null;

    public BadDayHamrHost(
        SandboxSession session,
        ulong seed = 1,
        string? sceneName = null,
        bool ownsSession = true)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _seed = seed;
        _sceneName = string.IsNullOrWhiteSpace(sceneName) ? _session.ExportScene().Name : sceneName!;
        _ownsSession = ownsSession;

        var builder = new SmartObjectOntologyBuilder();
        _fellaArchetype = builder.DefineArchetype<FellaAffordance>(interactionRange: 0f);
        _fellaLifeVar = _fellaArchetype.AddStateVar<FellaLifeState>();
        _fellaRestraintVar = _fellaArchetype.AddStateVar<FellaRestraintState>();
        _fellaSimVar = _fellaArchetype.AddStateVar<SimPlayState>();

        _fellaArchetype.AddAffordance(FellaAffordance.PokeFella);
        _fellaArchetype.AddAffordance(FellaAffordance.WoundFella);
        _fellaArchetype.AddAffordance(
            FellaAffordance.InjectPainkiller,
            when: _fellaLifeVar.Is(FellaLifeState.Alive) & _fellaSimVar.Is(SimPlayState.Playing));
        _fellaArchetype.AddAffordance(
            FellaAffordance.InjectHorny,
            when: _fellaLifeVar.Is(FellaLifeState.Alive) & _fellaSimVar.Is(SimPlayState.Playing));
        _fellaArchetype.AddAffordance(
            FellaAffordance.InjectClotting,
            when: _fellaLifeVar.Is(FellaLifeState.Alive) & _fellaSimVar.Is(SimPlayState.Playing));
        _fellaArchetype.AddAffordance(FellaAffordance.GrabFella);
        _fellaArchetype.AddAffordance(
            FellaAffordance.ReleaseRestraints,
            when: _fellaRestraintVar.Is(FellaRestraintState.Restrained),
            then: _fellaRestraintVar.Set(FellaRestraintState.Free));
        _fellaArchetype.AddAffordance(
            FellaAffordance.Sit,
            when: _fellaLifeVar.Is(FellaLifeState.Alive),
            then: _fellaRestraintVar.Set(FellaRestraintState.Restrained));
        _fellaArchetype.AddAffordance(FellaAffordance.SetFellaBrain);
        _fellaArchetype.AddAffordance(FellaAffordance.FreezeFella);
        _fellaArchetype.AddAffordance(FellaAffordance.UnfreezeFella);
        _fellaArchetype.AddAffordance(FellaAffordance.InspectFella);
        _fellaArchetype.AddAffordance(FellaAffordance.SelectFella);

        _propArchetype = builder.DefineArchetype<PropAffordance>(interactionRange: 0f);
        _propArchetype.AddAffordance(PropAffordance.PokeProp);
        _propArchetype.AddAffordance(PropAffordance.GrabProp);
        _propArchetype.AddAffordance(PropAffordance.FreezeProp);
        _propArchetype.AddAffordance(PropAffordance.UnfreezeProp);
        _propArchetype.AddAffordance(PropAffordance.SetPropTransform);
        _propArchetype.AddAffordance(PropAffordance.SetPropSize);
        _propArchetype.AddAffordance(PropAffordance.InspectProp);
        _propArchetype.AddAffordance(PropAffordance.SelectProp);

        _painBoxArchetype = builder.DefineArchetype<PainBoxAffordance>(interactionRange: 0f);
        _painBoxArchetype.AddAffordance(PainBoxAffordance.ConfigurePainBox);
        _painBoxArchetype.AddAffordance(PainBoxAffordance.MovePainBox);
        _painBoxArchetype.AddAffordance(PainBoxAffordance.InspectPainBox);
        _painBoxArchetype.AddAffordance(PainBoxAffordance.SelectPainBox);

        _emitterArchetype = builder.DefineArchetype<EmitterAffordance>(interactionRange: 0f);
        _emitterArchetype.AddAffordance(EmitterAffordance.ConfigureEmitter);
        _emitterArchetype.AddAffordance(EmitterAffordance.MoveEmitter);
        _emitterArchetype.AddAffordance(EmitterAffordance.InspectEmitter);
        _emitterArchetype.AddAffordance(EmitterAffordance.SelectEmitter);

        _ontology = builder.Build();
        RebuildHandles();
    }

    public EinheriObservation Observe()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        IReadOnlyList<SandboxEntityDef> entities = _session.Entities;
        SyncHandles(entities);

        _contactScratch.Clear();
        _lastObservedHandles.Clear();
        bool isPlaying = _session.Mode == SandboxMode.Play;

        for (int i = 0; i < entities.Count; i++)
        {
            SandboxEntityDef entity = entities[i];
            ulong handle = _entityToHandle[entity.Id];
            _lastObservedHandles.Add(handle);
            _contactScratch.Add(BuildContact(entity, handle, isPlaying));
        }

        if (_harnessPaused)
        {
            _bdsStateDirty = true;
        }

        double elapsed = _session.TickIndex * SandboxSession.TickSeconds;
        var tick = new EinheriTickContext(
            unchecked((uint)_session.TickIndex),
            (float)SandboxSession.TickSeconds,
            (float)elapsed,
            actorId: 1u,
            teamId: 1u,
            matchSeed: unchecked((int)_seed));

        var self = new EinheriSelfState(
            _operatorPos,
            _operatorVelocity,
            new Vector3(0f, 0f, -1f),
            healthRatio: 1f,
            shieldOrArmorRatio: 1f,
            heatOrResourceLoad: 0f,
            maxSpeed: 20f,
            maxAccel: 80f,
            turnRateRadPerSec: MathF.PI * 2f,
            maxWeaponRange: 100f,
            preferredRange: 2f,
            projectileSpeed: 0f,
            is3D: true,
            canFire: false,
            capabilities: Capabilities);

        return new EinheriObservation(
            tick,
            self,
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_contactScratch),
            EinheriZonePressure.None,
            _lastFeedback,
            MotionModel,
            _ontology);
    }

    public EinheriAffordanceEstimate EstimateAffordance(in TacticalIntent intent)
    {
        EinheriObservation obs = Observe();
        return EinheriAffordance.Estimate(Capabilities, in intent, in obs);
    }

    public EinheriExecutionFeedback Execute(in TacticalIntent intent)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        EinheriExecutionFeedback feedback;
        switch (intent.Kind)
        {
            case TacticalIntentKind.Hold:
                _operatorVelocity = Vector3.Zero;
                feedback = EinheriExecutionFeedback.Completed(TacticalIntentKind.Hold);
                break;

            case TacticalIntentKind.MoveTo:
            {
                if (!IsFiniteVec(intent.TargetPosition))
                {
                    EmitRefusal("move_refused", intent.TargetHandle, "MoveTo target position must be finite.");
                    feedback = EinheriExecutionFeedback.Blocked(
                        TacticalIntentKind.MoveTo,
                        intent.TargetHandle,
                        failureReason: EinheriFailureReason.InvalidTarget,
                        isTerminal: true);
                    break;
                }
                Vector3 nextPos = intent.TargetPosition;
                _operatorVelocity = SanitizeVec((nextPos - _operatorPos) / (float)SandboxSession.TickSeconds);
                _operatorPos = nextPos;
                if (_grabEntityId is not null)
                {
                    _session.MoveGrab(new BodyPoint(nextPos.X, nextPos.Y, nextPos.Z));
                }
                feedback = EinheriExecutionFeedback.Completed(TacticalIntentKind.MoveTo, intent.TargetHandle);
                break;
            }

            case TacticalIntentKind.RawOverride:
            {
                Vector3 moveAxis = intent.RawInput.MoveAxis;
                Vector3 delta = moveAxis * (float)SandboxSession.TickSeconds;
                Vector3 nextPos = _operatorPos + delta;
                if (!IsFiniteVec(moveAxis) || !IsFiniteVec(nextPos))
                {
                    EmitRefusal("move_refused", intent.TargetHandle, "RawOverride move axis must be finite.");
                    feedback = EinheriExecutionFeedback.Blocked(
                        TacticalIntentKind.RawOverride,
                        intent.TargetHandle,
                        failureReason: EinheriFailureReason.InvalidTarget,
                        isTerminal: true);
                    break;
                }
                _operatorVelocity = moveAxis;
                _operatorPos = nextPos;
                if (_grabEntityId is not null)
                {
                    _session.MoveGrab(new BodyPoint(_operatorPos.X, _operatorPos.Y, _operatorPos.Z));
                }
                feedback = EinheriExecutionFeedback.Completed(TacticalIntentKind.RawOverride);
                break;
            }

            case TacticalIntentKind.InteractObjective:
                feedback = ExecuteInteractObjective(in intent);
                break;

            default:
                feedback = new EinheriExecutionFeedback(
                    intent.Kind,
                    EinheriIntentStatus.Unsupported,
                    intent.TargetHandle,
                    failureReason: EinheriFailureReason.UnsupportedCapability,
                    isTerminal: true);
                break;
        }

        StepSandboxOneTick();
        _lastFeedback = feedback;
        return feedback;
    }

    private EinheriExecutionFeedback ExecuteInteractObjective(in TacticalIntent intent)
    {
        if (!_handleToEntity.TryGetValue(intent.TargetHandle, out string? entityId))
        {
            EmitRefusal("interact_refused", intent.TargetHandle, "Unknown or expired target handle.");
            return EinheriExecutionFeedback.InvalidHandle(TacticalIntentKind.InteractObjective, intent.TargetHandle);
        }

        if (!_ontology.TryGetAffordanceWireName(intent.Affordance, out string wireName))
        {
            EmitRefusal("interact_refused", intent.TargetHandle, "Invalid or unregistered affordance.");
            return EinheriExecutionFeedback.Blocked(
                TacticalIntentKind.InteractObjective,
                intent.TargetHandle,
                failureReason: EinheriFailureReason.InvalidTarget,
                isTerminal: true);
        }

        IReadOnlyList<SandboxEntityDef> entities = _session.Entities;
        SandboxEntityDef? targetDef = null;
        for (int i = 0; i < entities.Count; i++)
        {
            if (string.Equals(entities[i].Id, entityId, StringComparison.Ordinal))
            {
                targetDef = entities[i];
                break;
            }
        }
        if (targetDef is null)
        {
            EmitRefusal("interact_refused", intent.TargetHandle, $"Target '{entityId}' no longer exists.");
            return EinheriExecutionFeedback.InvalidHandle(TacticalIntentKind.InteractObjective, intent.TargetHandle);
        }

        EinheriContact contact = BuildContact(targetDef, intent.TargetHandle, _session.Mode == SandboxMode.Play);
        if (!_ontology.CanExecute(contact.SmartObject, intent.Affordance, Capabilities, EinheriActorTags.None, out EinheriFailureReason reason))
        {
            string msg = $"Affordance '{wireName}' refused on '{entityId}': {reason} (mode={_session.Mode}).";
            EmitRefusal("affordance_refused", intent.TargetHandle, msg);
            return EinheriExecutionFeedback.Blocked(
                TacticalIntentKind.InteractObjective,
                intent.TargetHandle,
                failureReason: reason,
                isTerminal: true);
        }

        bool ok = DispatchSandboxAction(wireName, entityId, customPayload: null, out EinheriFailureReason dispatchReason);
        return ok
            ? EinheriExecutionFeedback.Completed(TacticalIntentKind.InteractObjective, intent.TargetHandle)
            : EinheriExecutionFeedback.Blocked(
                TacticalIntentKind.InteractObjective,
                intent.TargetHandle,
                failureReason: dispatchReason == EinheriFailureReason.None ? EinheriFailureReason.PreconditionNotMet : dispatchReason,
                isTerminal: true);
    }

    private void StepSandboxOneTick()
    {
        if (_session.Mode != SandboxMode.Play)
        {
            if (!_modeNotPlayEmitted)
            {
                _modeNotPlayEmitted = true;
                _pendingEvents.Add("sandbox:mode_not_play");
                AddStructuredEvent("sandbox:mode_not_play", 0UL, detail: $"mode={_session.Mode}");
            }
            return;
        }

        _modeNotPlayEmitted = false;
        _session.Step();
        DrainSessionQueues();
        _bdsStateDirty = true;
    }

    private void DrainSessionQueues()
    {
        while (true)
        {
            int count = _session.DrainEvents(_sandboxEventScratch);
            if (count == 0) break;
            for (int i = 0; i < count; i++)
            {
                SandboxEvent ev = _sandboxEventScratch[i];
                ulong handle = ResolveHandle(ev.EntityId);
                if (ev.BrokenJointId is not null)
                {
                    if (string.Equals(ev.EntityId, ev.BrokenJointId, StringComparison.Ordinal))
                    {
                        _pendingEvents.Add($"joint_broken:{ev.BrokenJointId}");
                        AddStructuredEvent("joint_broken", 0UL, detail: ev.BrokenJointId);
                    }
                    else
                    {
                        _pendingEvents.Add($"joint_severed:{ev.BrokenJointId}");
                        AddStructuredEvent("joint_severed", handle, detail: ev.BrokenJointId);
                    }
                }
                if (ev.Events != TickEvents.None)
                {
                    EmitTickEventFlags(ev.EntityId, handle, ev.Events);
                }
            }
        }

        while (true)
        {
            int count = _session.DrainImpacts(_sandboxImpactScratch);
            if (count == 0) break;
            double simTimeS = _session.TickIndex * SandboxSession.TickSeconds;
            for (int i = 0; i < count; i++)
            {
                SandboxImpactEvent imp = _sandboxImpactScratch[i];
                _pendingCollisions.Add(new HamrCollisionEvent
                {
                    OtherHandle = 0UL,
                    Kind = "impact",
                    ApproachSpeed = imp.ApproachSpeed,
                    Impulse = imp.Impulse,
                    Point = new[] { imp.Point.X, imp.Point.Y, imp.Point.Z },
                    SimTimeS = Math.Round(simTimeS, 4),
                });
            }
        }
    }

    private void EmitTickEventFlags(string entityId, ulong handle, TickEvents flags)
    {
        if ((flags & TickEvents.Died) != 0)
        {
            _pendingEvents.Add($"fella_died:{entityId}");
            AddStructuredEvent("fella_died", handle, detail: entityId);
        }
        if ((flags & TickEvents.WillBroke) != 0)
        {
            _pendingEvents.Add($"fella_will_broke:{entityId}");
            AddStructuredEvent("fella_will_broke", handle, detail: entityId);
        }
        if ((flags & TickEvents.Gasp) != 0)
        {
            _pendingEvents.Add($"fella_gasp:{entityId}");
            AddStructuredEvent("fella_gasp", handle, detail: entityId);
        }
        if ((flags & TickEvents.GoalChanged) != 0)
        {
            _pendingEvents.Add($"fella_goal_changed:{entityId}");
            AddStructuredEvent("fella_goal_changed", handle, detail: entityId);
        }
        if ((flags & TickEvents.Frustrated) != 0)
        {
            _pendingEvents.Add($"fella_frustrated:{entityId}");
            AddStructuredEvent("fella_frustrated", handle, detail: entityId);
        }
        if ((flags & TickEvents.Flinch) != 0)
        {
            _pendingEvents.Add($"fella_flinch:{entityId}");
            AddStructuredEvent("fella_flinch", handle, detail: entityId);
        }
    }

    public void ApplyDevOp(HamrDevOp op)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (op is null) return;

        if (op.Reset)
        {
            _session.ResetToSetup();
            _grabEntityId = null;
            _selectedEntityId = null;
            _modeNotPlayEmitted = false;
            _operatorVelocity = Vector3.Zero;
            RebuildHandles();
            RecordActionResult(true, "reset", message: "Reset to setup.");
            _pendingEvents.Add("dev_op:reset");
            _bdsStateDirty = true;
        }

        if (op.Teleport is not null)
        {
            Vector3 target = HamrJson.ToVector3(op.Teleport);
            _operatorPos = target;
            _operatorVelocity = Vector3.Zero;
            if (_grabEntityId is not null)
            {
                _session.MoveGrab(new BodyPoint(target.X, target.Y, target.Z));
            }
            _bdsStateDirty = true;
        }

        if (!string.IsNullOrWhiteSpace(op.SwapArchetype))
        {
            string msg = $"swap_archetype '{op.SwapArchetype}' is unsupported in BadDayHamrHost.";
            _pendingEvents.Add($"dev_op_unsupported:{msg}");
            AddStructuredEvent("action_error", 0UL, detail: msg);
            RecordActionResult(false, "swap_archetype", message: msg);
        }

        if (!string.IsNullOrWhiteSpace(op.CustomOp))
        {
            DispatchSandboxAction(op.CustomOp!.Trim(), targetEntityId: null, op.CustomPayload, out _);
        }
        else if (!string.IsNullOrWhiteSpace(op.CustomPayload))
        {
            const string msg = "custom_payload provided without custom_op.";
            _pendingEvents.Add($"custom_op_error:{msg}");
            AddStructuredEvent("action_error", 0UL, detail: msg);
            RecordActionResult(false, "custom_op", message: msg);
        }
    }

    public void SetCamera(float? yawDeg, float? pitchDeg, string? mode)
    {
        // Headless host: no viewport camera.
    }

    public void SyncPauseState(bool paused)
    {
        // Single-owner pause invariant: only sets _harnessPaused and NEVER overwrites SandboxSession.Mode.
        _harnessPaused = paused;
        if (paused)
        {
            _bdsStateDirty = true;
        }
    }

    public void FlushRender()
    {
        // Headless host: no render pipeline.
    }

    public string? CaptureFramePng(string outPath)
    {
        // Headless visionless host: no framebuffer capture.
        return null;
    }

    public void DrainCollisions(List<HamrCollisionEvent> destination)
    {
        if (destination is null) throw new ArgumentNullException(nameof(destination));
        if (_pendingCollisions.Count > 0)
        {
            destination.AddRange(_pendingCollisions);
            _pendingCollisions.Clear();
        }
    }

    public void DrainEvents(List<string> destination)
    {
        if (destination is null) throw new ArgumentNullException(nameof(destination));
        if (_pendingEvents.Count > 0)
        {
            destination.AddRange(_pendingEvents);
            _pendingEvents.Clear();
        }
        if (_harnessPaused && _bdsStateDirty)
        {
            destination.Add("bds_state:" + BuildBdsStateJson());
            _bdsStateDirty = false;
        }
    }

    public void RequestQuit(int exitCode)
    {
        QuitRequested = true;
        QuitExitCode = exitCode;
    }

    public HamrContactDescriptor? DescribeSelf()
    {
        return new HamrContactDescriptor
        {
            DisplayName = "Sandbox Operator",
            Category = "operator",
            Tags = new List<string>
            {
                "operator",
                $"mode:{_session.Mode.ToString().ToLowerInvariant()}",
            },
            Stats = new Dictionary<string, float>(StringComparer.Ordinal)
            {
                ["mode"] = (float)_session.Mode,
                ["tick_index"] = _session.TickIndex,
                ["entity_count"] = _session.Entities.Count,
                ["joint_count"] = _session.Joints.Count,
                ["grabbing"] = _grabEntityId is not null ? 1f : 0f,
                ["harness_paused"] = _harnessPaused ? 1f : 0f,
            },
        };
    }

    public HamrContactDescriptor? DescribeContact(ulong handleId)
    {
        // Fog-of-war invariant: only describe handles present in the latest observation.
        if (!_lastObservedHandles.Contains(handleId) || !_handleToEntity.TryGetValue(handleId, out string? entityId))
        {
            return null;
        }

        SandboxEntityDef? def = FindEntityDef(entityId);
        if (def is null)
        {
            return null;
        }

        switch (def.Kind)
        {
            case SandboxEntityKind.Fella:
            {
                SandboxFellaState? fs = _session.GetFellaState(entityId);
                if (fs is not { } s) return null;
                return new HamrContactDescriptor
                {
                    DisplayName = def.Name,
                    Category = "fella",
                    Tags = new List<string>
                    {
                        def.Id,
                        $"brain:{s.Brain.ToString().ToLowerInvariant()}",
                        s.Dead ? "dead" : "alive",
                        s.Restrained ? "restrained" : "free",
                        s.Frozen ? "frozen" : "unfrozen",
                    },
                    Stats = new Dictionary<string, float>(StringComparer.Ordinal)
                    {
                        ["pain"] = (float)s.Pain,
                        ["strain"] = (float)s.Strain,
                        ["arousal"] = (float)s.Arousal,
                        ["will"] = (float)s.Will,
                        ["resolve"] = (float)s.Resolve,
                        ["air_hunger"] = (float)s.AirHunger,
                        ["consciousness"] = (float)s.Consciousness,
                        ["blood_loss"] = (float)s.BloodLoss,
                        ["wounds"] = s.Wounds,
                        ["horny"] = (float)s.Horny,
                        ["analgesia"] = (float)s.Analgesia,
                        ["clotting"] = (float)s.Clotting,
                    },
                };
            }
            case SandboxEntityKind.Prop:
                return new HamrContactDescriptor
                {
                    DisplayName = def.Name,
                    Category = "prop",
                    Tags = new List<string>
                    {
                        def.Id,
                        $"shape:{def.Shape.ToString().ToLowerInvariant()}",
                        def.Frozen ? "frozen" : "dynamic",
                    },
                    Stats = new Dictionary<string, float>(StringComparer.Ordinal)
                    {
                        ["size_x"] = def.SizeX,
                        ["size_y"] = def.SizeY,
                        ["size_z"] = def.SizeZ,
                        ["density"] = def.Density,
                        ["friction"] = def.Friction,
                        ["restitution"] = def.Restitution,
                    },
                };
            case SandboxEntityKind.PainBox:
                return new HamrContactDescriptor
                {
                    DisplayName = def.Name,
                    Category = "pain_box",
                    Tags = new List<string> { def.Id },
                    Stats = new Dictionary<string, float>(StringComparer.Ordinal)
                    {
                        ["intensity"] = (float)def.Intensity,
                        ["live_intensity"] = (float)_session.GetLiveIntensity(def.Id),
                        ["size_x"] = def.SizeX,
                        ["size_y"] = def.SizeY,
                        ["size_z"] = def.SizeZ,
                        ["ramp_seconds"] = (float)def.RampSeconds,
                        ["jitter"] = (float)def.Jitter,
                    },
                };
            case SandboxEntityKind.Emitter:
                return new HamrContactDescriptor
                {
                    DisplayName = def.Name,
                    Category = "emitter",
                    Tags = new List<string>
                    {
                        def.Id,
                        $"channel:{def.Channel.ToString().ToLowerInvariant()}",
                    },
                    Stats = new Dictionary<string, float>(StringComparer.Ordinal)
                    {
                        ["intensity"] = (float)def.Intensity,
                        ["live_intensity"] = (float)_session.GetLiveIntensity(def.Id),
                        ["radius"] = def.Radius,
                        ["onset_seconds"] = (float)def.OnsetSeconds,
                        ["duration_seconds"] = (float)def.DurationSeconds,
                        ["ramp_seconds"] = (float)def.RampSeconds,
                    },
                };
            default:
                return null;
        }
    }

    public void DrainStructuredEvents(List<HamrDigestEventDto> eventsOut)
    {
        if (eventsOut is null) throw new ArgumentNullException(nameof(eventsOut));
        if (_pendingStructuredEvents.Count > 0)
        {
            eventsOut.AddRange(_pendingStructuredEvents);
            _pendingStructuredEvents.Clear();
        }
    }

    private bool DispatchSandboxAction(
        string rawVerb,
        string? targetEntityId,
        string? customPayload,
        out EinheriFailureReason failureReason)
    {
        failureReason = EinheriFailureReason.None;
        string verb = NormalizeActionVerb(rawVerb);

        JsonDocument? doc = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(customPayload))
            {
                doc = JsonDocument.Parse(customPayload!);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new JsonException("custom_payload JSON root must be an object.");
                }
            }

            JsonElement root = doc is not null ? doc.RootElement : default;
            bool hasRoot = doc is not null;

            bool ok = ExecuteVerb(verb, rawVerb, targetEntityId, hasRoot, root, out failureReason);
            _bdsStateDirty = true;
            return ok;
        }
        catch (Exception ex) when (ex is JsonException || ex is ArgumentException || ex is InvalidOperationException || ex is FormatException || ex is OverflowException)
        {
            string msg = $"{rawVerb}: {ex.Message}";
            _pendingEvents.Add($"custom_op_error:{msg}");
            AddStructuredEvent("action_error", targetEntityId is not null ? ResolveHandle(targetEntityId) : 0UL, detail: msg);
            RecordActionResult(false, verb, entityId: targetEntityId, message: msg);
            failureReason = EinheriFailureReason.PreconditionNotMet;
            _bdsStateDirty = true;
            return false;
        }
        finally
        {
            doc?.Dispose();
        }
    }

    private bool ExecuteVerb(
        string verb,
        string rawVerb,
        string? targetEntityId,
        bool hasRoot,
        JsonElement root,
        out EinheriFailureReason failureReason)
    {
        failureReason = EinheriFailureReason.None;

        switch (verb)
        {
            case "load_preset":
            {
                string key = RequireString(hasRoot, root, "preset", "name", "key");
                SandboxSceneDef scene = ResolvePreset(key);
                if (TryGetULong(hasRoot, root, out ulong customSeed, "seed"))
                {
                    scene.Seed = customSeed;
                }
                _session.LoadScene(scene);
                _sceneName = scene.Name;
                _grabEntityId = null;
                _selectedEntityId = null;
                _modeNotPlayEmitted = false;
                RebuildHandles();
                bool play = TryGetBool(hasRoot, root, out bool playFlag, "play") && playFlag;
                if (play) _session.Play();
                RecordActionResult(true, verb, message: $"Loaded preset '{scene.Name}' (mode={_session.Mode}).");
                AddStructuredEvent(verb, 0UL, detail: scene.Name);
                return true;
            }

            case "list_presets":
            {
                var names = new List<string>(SandboxPresets.All.Count);
                foreach (SandboxPresetEntry p in SandboxPresets.All)
                {
                    names.Add($"{p.Key} ({p.Name})");
                }
                string summary = string.Join(", ", names);
                RecordActionResult(true, verb, message: summary, data: names);
                return true;
            }

            case "load_saved_scene":
            {
                string key = RequireString(hasRoot, root, "key", "scene");
                if (!_session.LoadSavedScene(key))
                {
                    return FailRefusal(verb, 0UL, null, $"Saved scene '{key}' not found.", EinheriFailureReason.InvalidTarget, out failureReason);
                }
                _sceneName = _session.ExportScene().Name;
                _grabEntityId = null;
                _selectedEntityId = null;
                _modeNotPlayEmitted = false;
                RebuildHandles();
                bool play = TryGetBool(hasRoot, root, out bool playFlag, "play") && playFlag;
                if (play) _session.Play();
                RecordActionResult(true, verb, message: $"Loaded saved scene '{key}' (mode={_session.Mode}).");
                AddStructuredEvent(verb, 0UL, detail: key);
                return true;
            }

            case "save_scene":
            {
                string key = RequireString(hasRoot, root, "key", "scene");
                string? name = TryGetString(hasRoot, root, "name");
                _session.SaveScene(key, name);
                if (!string.IsNullOrWhiteSpace(name)) _sceneName = name!;
                RecordActionResult(true, verb, message: $"Saved scene '{key}'.");
                return true;
            }

            case "delete_saved_scene":
            {
                string key = RequireString(hasRoot, root, "key", "scene");
                bool deleted = _session.DeleteSavedScene(key);
                if (!deleted)
                {
                    return FailRefusal(verb, 0UL, null, $"Saved scene '{key}' not found.", EinheriFailureReason.InvalidTarget, out failureReason);
                }
                RecordActionResult(true, verb, message: $"Deleted saved scene '{key}'.");
                return true;
            }

            case "list_saved_scenes":
            {
                IReadOnlyList<SandboxSceneEntry> entries = _session.ListSavedScenes();
                var list = new List<string>(entries.Count);
                foreach (SandboxSceneEntry e in entries)
                {
                    list.Add($"{e.Key} ({e.Name})");
                }
                RecordActionResult(true, verb, message: string.Join(", ", list), data: list);
                return true;
            }

            case "spawn_fella":
            {
                (float X, float Y, float Z) pos = TryGetVec3(hasRoot, root, "position") ?? (0f, 0f, 0f);
                FellaBrainKind brain = TryGetString(hasRoot, root, "brain") is { } bStr
                    ? ParseBrainKind(bStr)
                    : FellaBrainKind.Office;
                bool restrained = !TryGetBool(hasRoot, root, out bool restVal, "restrained") || restVal;
                double payment = TryGetDouble(hasRoot, root, out double payVal, "payment") ? payVal : 100.0;
                double slowScale = TryGetDouble(hasRoot, root, out double slowVal, "slow_scale") ? slowVal : 20.0;
                string? name = TryGetString(hasRoot, root, "name");
                string? id = TryGetString(hasRoot, root, "id");

                string newId = _session.SpawnFella(pos, brain, restrained, payment, slowScale, name, id);
                SyncHandles();
                _selectedEntityId = newId;
                ulong h = ResolveHandle(newId);
                RecordActionResult(true, verb, entityId: newId, message: $"Spawned fella '{newId}'.");
                AddStructuredEvent(verb, h, detail: newId);
                return true;
            }

            case "spawn_prop":
            {
                SandboxPropShape shape = TryGetString(hasRoot, root, "shape") is { } sStr
                    ? ParsePropShape(sStr)
                    : SandboxPropShape.Box;
                (float X, float Y, float Z) pos = TryGetVec3(hasRoot, root, "position") ?? (0f, 1f, 0f);
                (float X, float Y, float Z) size = TryGetVec3(hasRoot, root, "size", "half_extents")
                    ?? (TryGetFloat(hasRoot, root, out float rVal, "radius") ? (rVal, rVal, rVal) : (0.25f, 0.25f, 0.25f));
                float density = TryGetFloat(hasRoot, root, out float dens, "density") ? dens : 500f;
                float friction = TryGetFloat(hasRoot, root, out float fric, "friction") ? fric : 0.6f;
                float restitution = TryGetFloat(hasRoot, root, out float rest, "restitution") ? rest : 0f;
                bool frozen = TryGetBool(hasRoot, root, out bool frz, "frozen") && frz;
                (float X, float Y, float Z, float W) rot = TryGetQuat(hasRoot, root, "rotation") ?? (0f, 0f, 0f, 1f);
                string? name = TryGetString(hasRoot, root, "name");
                string? id = TryGetString(hasRoot, root, "id");

                string newId = _session.SpawnProp(shape, pos, size, density, friction, restitution, frozen, rot, name, id);
                SyncHandles();
                _selectedEntityId = newId;
                ulong h = ResolveHandle(newId);
                RecordActionResult(true, verb, entityId: newId, message: $"Spawned prop '{newId}'.");
                AddStructuredEvent(verb, h, detail: newId);
                return true;
            }

            case "spawn_pain_box":
            {
                (float X, float Y, float Z) pos = TryGetVec3(hasRoot, root, "position") ?? (-0.210f, 1.116f, 0.441f);
                (float X, float Y, float Z) halfExtents = TryGetVec3(hasRoot, root, "half_extents", "size") ?? (0.155f, 0.155f, 0.155f);
                double intensity = TryGetDouble(hasRoot, root, out double inten, "intensity") ? inten : 0.8;
                double ramp = TryGetDouble(hasRoot, root, out double rampVal, "ramp_seconds") ? rampVal : 2.0;
                double jitter = TryGetDouble(hasRoot, root, out double jitVal, "jitter") ? jitVal : 0.1;
                string? name = TryGetString(hasRoot, root, "name");
                string? id = TryGetString(hasRoot, root, "id");

                string newId = _session.SpawnPainBox(pos, halfExtents, intensity, ramp, jitter, name, id);
                SyncHandles();
                _selectedEntityId = newId;
                ulong h = ResolveHandle(newId);
                RecordActionResult(true, verb, entityId: newId, message: $"Spawned pain_box '{newId}'.");
                AddStructuredEvent(verb, h, detail: newId);
                return true;
            }

            case "spawn_emitter":
            {
                Channel channel = TryGetString(hasRoot, root, "channel") is { } cStr
                    ? ParseChannel(cStr)
                    : Channel.Audio;
                (float X, float Y, float Z) pos = TryGetVec3(hasRoot, root, "position") ?? (0f, 1.6f, 0f);
                float radius = TryGetFloat(hasRoot, root, out float rad, "radius") ? rad : 10f;
                double intensity = TryGetDouble(hasRoot, root, out double inten, "intensity") ? inten : 0.3;
                double onset = TryGetDouble(hasRoot, root, out double onsetVal, "onset_seconds") ? onsetVal : 0.0;
                double? period = TryGetDouble(hasRoot, root, out double periodVal, "period_seconds") ? periodVal : null;
                double duration = TryGetDouble(hasRoot, root, out double durVal, "duration_seconds") ? durVal : 0.0;
                double jitter = TryGetDouble(hasRoot, root, out double jitVal, "jitter") ? jitVal : 0.1;
                double ramp = TryGetDouble(hasRoot, root, out double rampVal, "ramp_seconds") ? rampVal : 0.0;
                string? name = TryGetString(hasRoot, root, "name");
                string? id = TryGetString(hasRoot, root, "id");

                string newId = _session.SpawnEmitter(channel, pos, radius, intensity, onset, period, duration, jitter, ramp, name, id);
                SyncHandles();
                _selectedEntityId = newId;
                ulong h = ResolveHandle(newId);
                RecordActionResult(true, verb, entityId: newId, message: $"Spawned emitter '{newId}'.");
                AddStructuredEvent(verb, h, detail: newId);
                return true;
            }

            case "duplicate_entity":
            {
                string id = RequireTargetEntityId(targetEntityId, hasRoot, root);
                (float X, float Y, float Z) offset = TryGetVec3(hasRoot, root, "offset") ?? (0.5f, 0f, 0f);
                string? newIdReq = TryGetString(hasRoot, root, "new_id");
                string newId = _session.DuplicateEntity(id, offset, newIdReq);
                SyncHandles();
                _selectedEntityId = newId;
                RecordActionResult(true, verb, entityId: newId, message: $"Duplicated '{id}' -> '{newId}'.");
                AddStructuredEvent(verb, ResolveHandle(newId), detail: $"{id}->{newId}");
                return true;
            }

            case "remove_entity":
            {
                string id = RequireTargetEntityId(targetEntityId, hasRoot, root);
                if (_grabEntityId == id) _grabEntityId = null;
                if (!_session.RemoveEntity(id))
                {
                    return FailRefusal(verb, 0UL, id, $"Entity '{id}' not found.", EinheriFailureReason.InvalidTarget, out failureReason);
                }
                if (_selectedEntityId == id) _selectedEntityId = null;
                SyncHandles();
                RecordActionResult(true, verb, entityId: id, message: $"Removed '{id}'.");
                AddStructuredEvent(verb, 0UL, detail: id);
                return true;
            }

            case "rename_entity":
            {
                string id = RequireTargetEntityId(targetEntityId, hasRoot, root);
                string name = RequireString(hasRoot, root, "name");
                _session.RenameEntity(id, name);
                RecordActionResult(true, verb, entityId: id, message: $"Renamed '{id}' to '{name}'.");
                return true;
            }

            case "set_transform":
            {
                string id = RequireTargetEntityId(targetEntityId, hasRoot, root);
                (float X, float Y, float Z) pos = TryGetVec3(hasRoot, root, "position")
                    ?? throw new ArgumentException("set_transform requires 'position' [x,y,z].");
                (float X, float Y, float Z, float W)? rot = TryGetQuat(hasRoot, root, "rotation");
                _session.SetEntityTransform(id, pos, rot);
                RecordActionResult(true, verb, entityId: id, message: $"Transformed '{id}'.");
                return true;
            }

            case "set_frozen":
            {
                string id = RequireTargetEntityId(targetEntityId, hasRoot, root);
                bool frozen;
                if (string.Equals(rawVerb, "freeze_fella", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(rawVerb, "freeze_prop", StringComparison.OrdinalIgnoreCase))
                {
                    frozen = true;
                }
                else if (string.Equals(rawVerb, "unfreeze_fella", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(rawVerb, "unfreeze_prop", StringComparison.OrdinalIgnoreCase))
                {
                    frozen = false;
                }
                else if (!TryGetBool(hasRoot, root, out frozen, "frozen"))
                {
                    throw new ArgumentException("set_frozen requires boolean 'frozen'.");
                }
                _session.SetEntityFrozen(id, frozen);
                RecordActionResult(true, verb, entityId: id, message: $"Set '{id}' frozen={frozen}.");
                return true;
            }

            case "set_prop_size":
            {
                string id = RequireTargetEntityId(targetEntityId, hasRoot, root);
                (float X, float Y, float Z) size = TryGetVec3(hasRoot, root, "size")
                    ?? throw new ArgumentException("set_prop_size requires 'size' [x,y,z].");
                _session.SetPropSize(id, size);
                RecordActionResult(true, verb, entityId: id, message: $"Resized prop '{id}'.");
                return true;
            }

            case "set_pain_box":
            {
                string id = RequireTargetEntityId(targetEntityId, hasRoot, root);
                bool changed = false;
                if (TryGetDouble(hasRoot, root, out double intensity, "intensity"))
                {
                    _session.SetPainBoxIntensity(id, intensity);
                    changed = true;
                }
                if (TryGetVec3(hasRoot, root, "half_extents", "size") is { } ext)
                {
                    _session.SetPainBoxExtents(id, ext);
                    changed = true;
                }
                bool hasRamp = TryGetDouble(hasRoot, root, out double ramp, "ramp_seconds");
                bool hasJitter = TryGetDouble(hasRoot, root, out double jitter, "jitter");
                if (hasRamp || hasJitter)
                {
                    SandboxEntityDef cur = FindEntityDef(id) ?? throw new ArgumentException($"Unknown PainBox '{id}'.");
                    _session.SetPainBoxSchedule(id, hasRamp ? ramp : cur.RampSeconds, hasJitter ? jitter : cur.Jitter);
                    changed = true;
                }
                if (!changed) throw new ArgumentException("set_pain_box requires at least one parameter.");
                RecordActionResult(true, verb, entityId: id, message: $"Updated PainBox '{id}'.");
                return true;
            }

            case "set_emitter":
            {
                string id = RequireTargetEntityId(targetEntityId, hasRoot, root);
                bool changed = false;
                if (TryGetDouble(hasRoot, root, out double intensity, "intensity"))
                {
                    _session.SetEmitterIntensity(id, intensity);
                    changed = true;
                }
                if (TryGetString(hasRoot, root, "channel") is { } chStr)
                {
                    _session.SetEmitterChannel(id, ParseChannel(chStr));
                    changed = true;
                }
                if (TryGetFloat(hasRoot, root, out float radius, "radius"))
                {
                    _session.SetEmitterRadius(id, radius);
                    changed = true;
                }
                bool hasOnset = TryGetDouble(hasRoot, root, out double onset, "onset_seconds");
                JsonElement periodEl = default;
                bool hasPeriodKey = hasRoot && root.TryGetProperty("period_seconds", out periodEl);
                bool hasDuration = TryGetDouble(hasRoot, root, out double duration, "duration_seconds");
                bool hasJitter = TryGetDouble(hasRoot, root, out double jitter, "jitter");
                bool hasRamp = TryGetDouble(hasRoot, root, out double ramp, "ramp_seconds");
                if (hasOnset || hasPeriodKey || hasDuration || hasJitter || hasRamp)
                {
                    SandboxEntityDef cur = FindEntityDef(id) ?? throw new ArgumentException($"Unknown Emitter '{id}'.");
                    double? period = cur.PeriodSeconds;
                    if (hasPeriodKey)
                    {
                        if (periodEl.ValueKind == JsonValueKind.Null)
                        {
                            period = null;
                        }
                        else if (periodEl.ValueKind == JsonValueKind.Number)
                        {
                            period = GetFiniteDouble(periodEl, "period_seconds");
                        }
                        else
                        {
                            throw new ArgumentException("Property 'period_seconds' must be a finite number or null.");
                        }
                    }
                    _session.SetEmitterSchedule(
                        id,
                        hasOnset ? onset : cur.OnsetSeconds,
                        period,
                        hasDuration ? duration : cur.DurationSeconds,
                        hasJitter ? jitter : cur.Jitter,
                        hasRamp ? ramp : cur.RampSeconds);
                    changed = true;
                }
                if (!changed) throw new ArgumentException("set_emitter requires at least one parameter.");
                RecordActionResult(true, verb, entityId: id, message: $"Updated Emitter '{id}'.");
                return true;
            }

            case "set_fella_brain":
            {
                string id = RequireTargetEntityId(targetEntityId, hasRoot, root);
                string brainStr = RequireString(hasRoot, root, "brain");
                FellaBrainKind brain = ParseBrainKind(brainStr);
                double? payment = TryGetDouble(hasRoot, root, out double payVal, "payment") ? payVal : null;
                _session.SetFellaBrain(id, brain, payment);
                SyncHandles();
                ulong h = ResolveHandle(id);
                RecordActionResult(true, verb, entityId: id, message: $"Set '{id}' brain={brain}.");
                AddStructuredEvent(verb, h, detail: $"{id}:{brain}");
                return true;
            }

            case "release_restraints":
            {
                string id = RequireTargetEntityId(targetEntityId, hasRoot, root);
                _session.ReleaseFellaRestraints(id);
                ulong h = ResolveHandle(id);
                RecordActionResult(true, verb, entityId: id, message: $"Released restraints on '{id}'.");
                AddStructuredEvent(verb, h, detail: id);
                return true;
            }

            case "sit":
            {
                string id = RequireTargetEntityId(targetEntityId, hasRoot, root);
                string seatId = RequireString(hasRoot, root, "seat", "seat_id", "prop_id");
                _session.SitFellaOn(id, seatId);
                ulong h = ResolveHandle(id);
                RecordActionResult(true, verb, entityId: id, message: $"Seated '{id}' on '{seatId}'.");
                AddStructuredEvent(verb, h, detail: $"{id}->{seatId}");
                return true;
            }

            case "create_joint":
            {
                string kindStr = RequireString(hasRoot, root, "kind");
                SandboxJointKind kind = ParseJointKind(kindStr);
                string entityAId = RequireString(hasRoot, root, "entity_a", "entity_a_id");
                int partAIndex = ResolvePartArg(entityAId, hasRoot, root, "part_a", "part_a_index", defaultForFella: "Pelvis");
                string? entityBId = TryGetString(hasRoot, root, "entity_b", "entity_b_id");
                int? partBIndex = entityBId is null
                    ? null
                    : ResolvePartArg(entityBId, hasRoot, root, "part_b", "part_b_index", defaultForFella: "Pelvis");

                (float X, float Y, float Z) anchor = TryGetVec3(hasRoot, root, "anchor")
                    ?? GetBodyWorldPosition(entityAId, partAIndex);
                (float X, float Y, float Z)? anchorB = TryGetVec3(hasRoot, root, "anchor_b");
                if (anchorB is null && kind == SandboxJointKind.Rope && entityBId is not null)
                {
                    anchorB = GetBodyWorldPosition(entityBId, partBIndex ?? -1);
                }
                (float X, float Y, float Z) axis = TryGetVec3(hasRoot, root, "axis") ?? (0f, 1f, 0f);
                float breakForce = TryGetFloat(hasRoot, root, out float bf, "break_force") ? bf : float.PositiveInfinity;
                float breakTorque = TryGetFloat(hasRoot, root, out float bt, "break_torque") ? bt : float.PositiveInfinity;
                float restLength = TryGetFloat(hasRoot, root, out float rl, "rest_length") ? rl : 0f;
                string? id = TryGetString(hasRoot, root, "id");

                string jointId = _session.CreateJoint(
                    kind,
                    entityAId,
                    partAIndex,
                    entityBId,
                    partBIndex,
                    anchor,
                    axis,
                    breakForce,
                    breakTorque,
                    id,
                    anchorB,
                    restLength);

                RecordActionResult(true, verb, entityId: entityAId, jointId: jointId, message: $"Created {kind} joint '{jointId}'.");
                AddStructuredEvent(verb, ResolveHandle(entityAId), detail: $"{jointId}:{kind}");
                return true;
            }

            case "remove_joint":
            {
                string jointId = RequireString(hasRoot, root, "id", "joint_id");
                if (!_session.RemoveJoint(jointId))
                {
                    return FailRefusal(verb, 0UL, null, $"Joint '{jointId}' not found.", EinheriFailureReason.InvalidTarget, out failureReason);
                }
                RecordActionResult(true, verb, jointId: jointId, message: $"Removed joint '{jointId}'.");
                AddStructuredEvent(verb, 0UL, detail: jointId);
                return true;
            }

            case "begin_grab":
            {
                string id = RequireTargetEntityId(targetEntityId, hasRoot, root);
                int partIndex = ResolvePartArg(id, hasRoot, root, "part", "part_index", defaultForFella: "Pelvis");
                (float X, float Y, float Z) pt = TryGetVec3(hasRoot, root, "point", "position")
                    ?? GetBodyWorldPosition(id, partIndex);
                float stiffness = TryGetFloat(hasRoot, root, out float stiff, "stiffness") ? stiff : DefaultStiffness;
                float damping = TryGetFloat(hasRoot, root, out float damp, "damping") ? damp : DefaultDamping;
                float? maxForce = TryGetFloat(hasRoot, root, out float mf, "max_force") ? mf : null;

                _session.BeginGrab(id, partIndex, new BodyPoint(pt.X, pt.Y, pt.Z), stiffness, damping, maxForce);
                _grabEntityId = id;
                _operatorPos = new Vector3(pt.X, pt.Y, pt.Z);
                RecordActionResult(true, verb, entityId: id, message: $"Grabbing '{id}' part {partIndex}.");
                AddStructuredEvent(verb, ResolveHandle(id), detail: $"{id}:{partIndex}");
                return true;
            }

            case "move_grab":
            {
                (float X, float Y, float Z) pt = TryGetVec3(hasRoot, root, "point", "position")
                    ?? throw new ArgumentException("move_grab requires 'point' [x,y,z].");
                _session.MoveGrab(new BodyPoint(pt.X, pt.Y, pt.Z));
                _operatorPos = new Vector3(pt.X, pt.Y, pt.Z);
                RecordActionResult(true, verb, entityId: _grabEntityId, message: $"Moved grab to [{pt.X:F3}, {pt.Y:F3}, {pt.Z:F3}].");
                return true;
            }

            case "end_grab":
            {
                string? prev = _grabEntityId;
                _session.EndGrab();
                _grabEntityId = null;
                RecordActionResult(true, verb, entityId: prev, message: "Ended grab.");
                AddStructuredEvent(verb, prev is not null ? ResolveHandle(prev) : 0UL, detail: prev);
                return true;
            }

            case "poke":
            {
                string id = RequireTargetEntityId(targetEntityId, hasRoot, root);
                int partIndex = ResolvePartArg(id, hasRoot, root, "part", "part_index", defaultForFella: "Pelvis");
                (float X, float Y, float Z) pt = TryGetVec3(hasRoot, root, "point", "position")
                    ?? GetBodyWorldPosition(id, partIndex);
                (float X, float Y, float Z) imp = TryGetVec3(hasRoot, root, "impulse") ?? (0f, 0f, 5f);
                _session.Poke(id, partIndex, new BodyPoint(pt.X, pt.Y, pt.Z), new BodyPoint(imp.X, imp.Y, imp.Z));
                ulong h = ResolveHandle(id);
                RecordActionResult(true, verb, entityId: id, message: $"Poked '{id}' part {partIndex}.");
                AddStructuredEvent(verb, h, detail: $"{id}:{partIndex}");
                return true;
            }

            case "wound":
            {
                string id = RequireTargetEntityId(targetEntityId, hasRoot, root);
                SandboxEntityDef def = FindEntityDef(id) ?? throw new ArgumentException($"Unknown entity '{id}'.");
                if (def.Kind != SandboxEntityKind.Fella)
                {
                    return FailRefusal(
                        verb,
                        ResolveHandle(id),
                        id,
                        $"wound requires a Fella entity ('{id}' is {def.Kind}).",
                        EinheriFailureReason.InvalidTarget,
                        out failureReason);
                }
                int partIndex = ResolvePartArg(id, hasRoot, root, "part", "part_index", defaultForFella: "Torso");
                var (defaultPt, defaultNormal) = GetDefaultSurfaceHit(id, partIndex);
                (float X, float Y, float Z) pt = TryGetVec3(hasRoot, root, "point", "position") ?? defaultPt;
                (float X, float Y, float Z) normal = TryGetVec3(hasRoot, root, "normal") ?? defaultNormal;

                bool hasDepth = TryGetDouble(hasRoot, root, out double depth, "depth");
                bool hasSeverity = TryGetDouble(hasRoot, root, out double severity, "severity");
                WoundTool tool = (hasDepth || hasSeverity)
                    ? new WoundTool(hasDepth ? depth : WoundTool.Knife.Depth, hasSeverity ? severity : WoundTool.Knife.Severity)
                    : WoundTool.Knife;

                ulong h = ResolveHandle(id);
                if (!_session.Wound(id, partIndex, new BodyPoint(pt.X, pt.Y, pt.Z), new BodyPoint(normal.X, normal.Y, normal.Z), tool))
                {
                    return FailRefusal(verb, h, id, $"Wound refused on '{id}' part {partIndex}.", EinheriFailureReason.PreconditionNotMet, out failureReason);
                }

                RecordActionResult(true, verb, entityId: id, message: $"Wounded '{id}' part {partIndex} (depth={tool.Depth:F3}, sev={tool.Severity:F1}).");
                AddStructuredEvent(verb, h, delta: (float)tool.Severity, detail: $"{id}:{partIndex}");
                return true;
            }

            case "inject_painkiller":
            case "inject_horny":
            case "inject_clotting":
            {
                string id = RequireTargetEntityId(targetEntityId, hasRoot, root);
                ulong h = ResolveHandle(id);
                bool causedStroke = false;
                bool injected = verb switch
                {
                    "inject_painkiller" => _session.InjectPainkiller(id),
                    "inject_horny" => _session.InjectHorny(id),
                    "inject_clotting" => _session.InjectClotting(id, out causedStroke),
                    _ => false,
                };
                if (!injected)
                {
                    string reason = $"Syringe '{verb}' refused on '{id}' (mode={_session.Mode}).";
                    return FailRefusal("syringe_refused", h, id, reason, EinheriFailureReason.PreconditionNotMet, out failureReason);
                }
                string message = causedStroke
                    ? $"Applied {verb} to '{id}' (caused stroke; no active bleed)."
                    : $"Applied {verb} to '{id}'.";
                string detail = causedStroke ? $"{id}:stroke" : id;
                RecordActionResult(true, verb, entityId: id, message: message);
                AddStructuredEvent(verb, h, detail: detail);
                return true;
            }

            case "play":
                _session.Play();
                _modeNotPlayEmitted = false;
                RecordActionResult(true, verb, message: "Entered Play mode.");
                AddStructuredEvent(verb, 0UL);
                return true;

            case "pause":
                _session.Pause();
                RecordActionResult(true, verb, message: "Entered Pause mode.");
                AddStructuredEvent(verb, 0UL);
                return true;

            case "step_once":
                _session.StepOnce();
                DrainSessionQueues();
                RecordActionResult(true, verb, message: $"Stepped once to tick {_session.TickIndex} (mode={_session.Mode}).");
                return true;

            case "reset_to_setup":
                _session.ResetToSetup();
                _grabEntityId = null;
                _selectedEntityId = null;
                _modeNotPlayEmitted = false;
                RebuildHandles();
                RecordActionResult(true, verb, message: "Reset to setup (mode=Edit).");
                AddStructuredEvent(verb, 0UL);
                return true;

            case "select_entity":
            {
                string? id = targetEntityId ?? TryGetString(hasRoot, root, "id", "entity_id");
                if (string.IsNullOrWhiteSpace(id))
                {
                    _selectedEntityId = null;
                    RecordActionResult(true, verb, message: "Cleared selection.");
                    return true;
                }
                if (FindEntityDef(id!) is null)
                {
                    return FailRefusal(verb, 0UL, id, $"Entity '{id}' not found.", EinheriFailureReason.InvalidTarget, out failureReason);
                }
                _selectedEntityId = id;
                RecordActionResult(true, verb, entityId: id, message: $"Selected '{id}'.");
                return true;
            }

            case "inspect":
            {
                string? id = targetEntityId ?? TryGetString(hasRoot, root, "id", "entity_id") ?? _selectedEntityId;
                if (string.IsNullOrWhiteSpace(id))
                {
                    RecordActionResult(true, verb, message: $"Scene '{_sceneName}', mode={_session.Mode}, tick={_session.TickIndex}, entities={_session.Entities.Count}, joints={_session.Joints.Count}.");
                    return true;
                }
                SandboxEntityDef def = FindEntityDef(id!) ?? throw new ArgumentException($"Unknown entity '{id}'.");
                if (def.Kind == SandboxEntityKind.Fella)
                {
                    SandboxFellaState? fs = _session.GetFellaState(id!);
                    RecordActionResult(true, verb, entityId: id, message: $"Inspected fella '{id}'.", data: fs);
                }
                else
                {
                    RecordActionResult(true, verb, entityId: id, message: $"Inspected {def.Kind} '{id}'.", data: def);
                }
                return true;
            }

            case "list_parts":
            {
                BodyPlan plan = _session.FellaPlan;
                var parts = new List<object>(plan.Parts.Count);
                for (int i = 0; i < plan.Parts.Count; i++)
                {
                    PartDef p = plan.Parts[i];
                    parts.Add(new { index = i, label = FormatSideLabel(p.Label, p.Side) });
                }
                var joints = new List<object>(plan.Joints.Count);
                for (int i = 0; i < plan.Joints.Count; i++)
                {
                    JointDef j = plan.Joints[i];
                    joints.Add(new { index = i, label = FormatSideLabel(j.Label, j.Side), parent = j.Parent, child = j.Child });
                }
                RecordActionResult(true, verb, message: $"Listed {parts.Count} parts and {joints.Count} joints.", data: new { parts, joints });
                return true;
            }

            default:
            {
                string msg = $"Unknown sandbox action '{rawVerb}'.";
                return FailRefusal("action_error", 0UL, targetEntityId, msg, EinheriFailureReason.UnsupportedCapability, out failureReason);
            }
        }
    }

    private bool FailRefusal(
        string kind,
        ulong handle,
        string? entityId,
        string message,
        EinheriFailureReason reason,
        out EinheriFailureReason reasonOut)
    {
        reasonOut = reason;
        EmitRefusal(kind, handle, message);
        RecordActionResult(false, kind, entityId: entityId, message: message);
        return false;
    }

    private void EmitRefusal(string kind, ulong handle, string message)
    {
        _pendingEvents.Add($"{kind}:{message}");
        AddStructuredEvent(kind, handle, detail: message);
    }

    private void AddStructuredEvent(string kind, ulong subjectHandle, float? delta = null, string? detail = null)
    {
        _pendingStructuredEvents.Add(new HamrDigestEventDto
        {
            SimTimeS = Math.Round(_session.TickIndex * SandboxSession.TickSeconds, 4),
            Kind = kind,
            SubjectHandle = subjectHandle,
            Delta = delta,
            Detail = detail,
        });
    }

    private void RecordActionResult(bool ok, string action, string? entityId = null, string? jointId = null, string? message = null, object? data = null)
    {
        _lastActionResult = new BdsActionResultDto
        {
            Ok = ok,
            Action = action,
            EntityId = entityId,
            JointId = jointId,
            Message = message,
            Data = data,
        };
    }

    private static string NormalizeActionVerb(string rawVerb)
    {
        string v = rawVerb.Trim().ToLowerInvariant();
        return v switch
        {
            "poke_fella" or "poke_prop" => "poke",
            "wound_fella" => "wound",
            "grab_fella" or "grab_prop" => "begin_grab",
            "freeze_fella" or "freeze_prop" or "unfreeze_fella" or "unfreeze_prop" => "set_frozen",
            "set_prop_transform" or "move_pain_box" or "move_emitter" => "set_transform",
            "configure_pain_box" => "set_pain_box",
            "configure_emitter" => "set_emitter",
            "inspect_fella" or "inspect_prop" or "inspect_pain_box" or "inspect_emitter" => "inspect",
            "select_fella" or "select_prop" or "select_pain_box" or "select_emitter" => "select_entity",
            _ => v,
        };
    }

    private EinheriContact BuildContact(SandboxEntityDef entity, ulong handle, bool isPlaying)
    {
        var pos = new Vector3(entity.X, entity.Y, entity.Z);
        switch (entity.Kind)
        {
            case SandboxEntityKind.Fella:
            {
                SandboxFellaState? fs = _session.GetFellaState(entity.Id);
                bool dead = fs is { Dead: true };
                bool restrained = fs is { Restrained: true };
                float health = dead ? 0f : (fs is { } s ? Math.Clamp(1f - (float)s.BloodLoss, 0f, 1f) : 1f);
                Vector3 aim = fs is { } s2 ? new Vector3(s2.Head.X, s2.Head.Y, s2.Head.Z) : pos;
                float threat = fs is { } s3 ? (float)Math.Clamp(s3.Pain, 0.0, 1.0) : 0f;

                SmartObjectSnapshot snap = _fellaArchetype.Snapshot(
                    _fellaLifeVar.Set(dead ? FellaLifeState.Dead : FellaLifeState.Alive) |
                    _fellaRestraintVar.Set(restrained ? FellaRestraintState.Restrained : FellaRestraintState.Free) |
                    _fellaSimVar.Set(isPlaying ? SimPlayState.Playing : SimPlayState.NotPlaying));

                EinheriContactFlags flags = EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight;
                if (dead) flags |= EinheriContactFlags.IsDisabled;

                return new EinheriContact(
                    handle,
                    EinheriContactKind.AlliedCombatant,
                    flags,
                    pos,
                    aimPosition: aim,
                    healthRatio: health,
                    threatScore: threat,
                    smartObject: snap);
            }

            case SandboxEntityKind.Prop:
                return new EinheriContact(
                    handle,
                    EinheriContactKind.Obstacle,
                    EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight,
                    pos,
                    healthRatio: 1f,
                    smartObject: _propArchetype.Snapshot());

            case SandboxEntityKind.PainBox:
            {
                double live = _session.GetLiveIntensity(entity.Id);
                EinheriContactFlags flags = EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight;
                if (live > 0.0) flags |= EinheriContactFlags.IsThreatening;
                return new EinheriContact(
                    handle,
                    EinheriContactKind.OrdnanceThreat,
                    flags,
                    pos,
                    healthRatio: 1f,
                    threatScore: (float)Math.Clamp(entity.Intensity / PainBox.MaxLevel, 0.0, 1.0),
                    smartObject: _painBoxArchetype.Snapshot());
            }

            case SandboxEntityKind.Emitter:
            {
                double live = _session.GetLiveIntensity(entity.Id);
                EinheriContactFlags flags = EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight;
                if (live > 0.0) flags |= EinheriContactFlags.IsPriority;
                return new EinheriContact(
                    handle,
                    EinheriContactKind.Objective,
                    flags,
                    pos,
                    healthRatio: 1f,
                    valueScore: (float)Math.Clamp(entity.Intensity, 0.0, 10.0),
                    smartObject: _emitterArchetype.Snapshot());
            }

            default:
                return new EinheriContact(handle, EinheriContactKind.Unknown, EinheriContactFlags.Visible, pos);
        }
    }

    private void RebuildHandles()
    {
        _entityToHandle.Clear();
        _handleToEntity.Clear();
        _nextHandle = 1;
        IReadOnlyList<SandboxEntityDef> entities = _session.Entities;
        for (int i = 0; i < entities.Count; i++)
        {
            ulong h = _nextHandle++;
            _entityToHandle[entities[i].Id] = h;
            _handleToEntity[h] = entities[i].Id;
        }
    }

    private void SyncHandles(IReadOnlyList<SandboxEntityDef>? entities = null)
    {
        entities ??= _session.Entities;
        var liveIds = new HashSet<string>(entities.Count, StringComparer.Ordinal);
        for (int i = 0; i < entities.Count; i++)
        {
            string id = entities[i].Id;
            liveIds.Add(id);
            if (!_entityToHandle.ContainsKey(id))
            {
                ulong h = _nextHandle++;
                _entityToHandle[id] = h;
                _handleToEntity[h] = id;
            }
        }

        if (_entityToHandle.Count > liveIds.Count)
        {
            var stale = new List<string>();
            foreach (string id in _entityToHandle.Keys)
            {
                if (!liveIds.Contains(id)) stale.Add(id);
            }
            for (int i = 0; i < stale.Count; i++)
            {
                if (_entityToHandle.Remove(stale[i], out ulong h))
                {
                    _handleToEntity.Remove(h);
                }
            }
        }
    }

    private ulong ResolveHandle(string entityId)
    {
        return _entityToHandle.TryGetValue(entityId, out ulong h) ? h : 0UL;
    }

    private SandboxEntityDef? FindEntityDef(string id)
    {
        IReadOnlyList<SandboxEntityDef> entities = _session.Entities;
        for (int i = 0; i < entities.Count; i++)
        {
            if (string.Equals(entities[i].Id, id, StringComparison.Ordinal))
            {
                return entities[i];
            }
        }
        return null;
    }

    private string RequireTargetEntityId(string? targetEntityId, bool hasRoot, JsonElement root)
    {
        if (!string.IsNullOrWhiteSpace(targetEntityId)) return targetEntityId!;
        if (TryGetString(hasRoot, root, "id", "entity_id") is { } fromJson) return fromJson;
        if (!string.IsNullOrWhiteSpace(_selectedEntityId) && FindEntityDef(_selectedEntityId!) is not null)
        {
            return _selectedEntityId!;
        }
        throw new ArgumentException("Action requires 'id' (or 'entity_id') or an active selected entity.");
    }

    private int ResolvePartArg(string entityId, bool hasRoot, JsonElement root, string key1, string key2, string defaultForFella)
    {
        SandboxEntityDef def = FindEntityDef(entityId) ?? throw new ArgumentException($"Unknown entity '{entityId}'.");
        if (def.Kind == SandboxEntityKind.Prop)
        {
            if (hasRoot && TryFindProperty(root, out JsonElement pEl, key1, key2) && pEl.ValueKind == JsonValueKind.Number)
            {
                return pEl.GetInt32();
            }
            return -1;
        }
        if (def.Kind != SandboxEntityKind.Fella)
        {
            throw new ArgumentException($"Entity '{entityId}' ({def.Kind}) has no physics parts.");
        }

        BodyPlan plan = _session.FellaPlan;
        if (hasRoot && TryFindProperty(root, out JsonElement el, key1, key2) && el.ValueKind != JsonValueKind.Null)
        {
            if (el.ValueKind == JsonValueKind.Number)
            {
                int idx = el.GetInt32();
                if ((uint)idx >= (uint)plan.Parts.Count)
                {
                    throw new ArgumentOutOfRangeException(key1, idx, $"Part index must be in [0, {plan.Parts.Count - 1}].");
                }
                return idx;
            }
            if (el.ValueKind == JsonValueKind.String)
            {
                string label = el.GetString() ?? string.Empty;
                for (int i = 0; i < plan.Parts.Count; i++)
                {
                    PartDef p = plan.Parts[i];
                    string full = FormatSideLabel(p.Label, p.Side);
                    if (string.Equals(full, label, StringComparison.OrdinalIgnoreCase) ||
                        (p.Side == Side.Center && string.Equals(p.Label, label, StringComparison.OrdinalIgnoreCase)))
                    {
                        return i;
                    }
                }
                throw new ArgumentException($"Unknown Fella part '{label}'.");
            }
        }

        return plan.PartIndex(defaultForFella);
    }

    private (float X, float Y, float Z) GetBodyWorldPosition(string entityId, int partIndex)
    {
        Box3DSoaView v = _session.View;
        for (int lane = 0; lane < v.Count; lane++)
        {
            if ((Box3DSoaKind)v.Kind[lane] == Box3DSoaKind.Removed) continue;
            if (_session.PartOf(v.StableId[lane]) is { } owner &&
                string.Equals(owner.EntityId, entityId, StringComparison.Ordinal) &&
                owner.PartIndex == partIndex)
            {
                return (v.PositionX[lane], v.PositionY[lane], v.PositionZ[lane]);
            }
        }
        SandboxEntityDef def = FindEntityDef(entityId) ?? throw new ArgumentException($"Unknown entity '{entityId}'.");
        return (def.X, def.Y, def.Z);
    }

    private ((float X, float Y, float Z) Point, (float X, float Y, float Z) Normal) GetDefaultSurfaceHit(string entityId, int partIndex)
    {
        if ((uint)partIndex >= (uint)_session.FellaPlan.Parts.Count)
        {
            throw new ArgumentException($"wound requires a Fella entity with a valid part index (got {partIndex} for '{entityId}').");
        }
        Box3DSoaView v = _session.View;
        for (int lane = 0; lane < v.Count; lane++)
        {
            if ((Box3DSoaKind)v.Kind[lane] == Box3DSoaKind.Removed) continue;
            if (_session.PartOf(v.StableId[lane]) is { } owner &&
                string.Equals(owner.EntityId, entityId, StringComparison.Ordinal) &&
                owner.PartIndex == partIndex)
            {
                PartDef pDef = _session.FellaPlan.Parts[partIndex];
                float surfaceZ = pDef.Shape == PartShape.Box ? pDef.Size.Z : pDef.Size.X;
                var q = new Quat(v.RotationX[lane], v.RotationY[lane], v.RotationZ[lane], v.RotationW[lane]);
                q.Rotate(0f, 0f, surfaceZ, out float ox, out float oy, out float oz);
                q.Rotate(0f, 0f, 1f, out float nx, out float ny, out float nz);
                return ((v.PositionX[lane] + ox, v.PositionY[lane] + oy, v.PositionZ[lane] + oz), (nx, ny, nz));
            }
        }
        return ((0f, 1f, 0f), (0f, 0f, 1f));
    }

    private string BuildBdsStateJson()
    {
        IReadOnlyList<SandboxEntityDef> entities = _session.Entities;
        SyncHandles(entities);
        IReadOnlyList<SandboxJointDef> joints = _session.Joints;
        Box3DSoaView view = _session.View;
        BodyPlan plan = _session.FellaPlan;

        // Gather all 19-part poses per Fella by scanning Box3DSoaView via SandboxSession.PartOf.
        var fellaPartsByEntity = new Dictionary<string, BdsPartPoseDto[]>(StringComparer.Ordinal);
        for (int lane = 0; lane < view.Count; lane++)
        {
            if ((Box3DSoaKind)view.Kind[lane] == Box3DSoaKind.Removed) continue;
            if (_session.PartOf(view.StableId[lane]) is not { } owner || owner.PartIndex < 0) continue;
            if ((uint)owner.PartIndex >= (uint)plan.Parts.Count) continue;

            if (!fellaPartsByEntity.TryGetValue(owner.EntityId, out BdsPartPoseDto[]? arr))
            {
                arr = new BdsPartPoseDto[plan.Parts.Count];
                fellaPartsByEntity[owner.EntityId] = arr;
            }
            PartDef pDef = plan.Parts[owner.PartIndex];
            arr[owner.PartIndex] = new BdsPartPoseDto
            {
                Index = owner.PartIndex,
                Label = FormatSideLabel(pDef.Label, pDef.Side),
                Position = new[] { F(view.PositionX[lane]), F(view.PositionY[lane]), F(view.PositionZ[lane]) },
                Rotation = new[] { F(view.RotationX[lane]), F(view.RotationY[lane]), F(view.RotationZ[lane]), F(view.RotationW[lane]) },
            };
        }

        var entityDtos = new List<BdsEntityDto>(entities.Count);
        var fellaDtos = new List<BdsFellaDto>();

        for (int i = 0; i < entities.Count; i++)
        {
            SandboxEntityDef e = entities[i];
            ulong handle = _entityToHandle[e.Id];

            entityDtos.Add(new BdsEntityDto
            {
                HandleId = handle,
                Id = e.Id,
                Name = e.Name,
                Kind = e.Kind switch
                {
                    SandboxEntityKind.Fella => "fella",
                    SandboxEntityKind.Prop => "prop",
                    SandboxEntityKind.PainBox => "pain_box",
                    SandboxEntityKind.Emitter => "emitter",
                    _ => "unknown",
                },
                Position = new[] { F(e.X), F(e.Y), F(e.Z) },
                Rotation = new[] { F(e.RotX), F(e.RotY), F(e.RotZ), F(e.RotW) },
                Frozen = e.Frozen,
                Shape = e.Kind == SandboxEntityKind.Prop ? e.Shape.ToString().ToLowerInvariant() : null,
                Size = (e.Kind == SandboxEntityKind.Prop || e.Kind == SandboxEntityKind.PainBox)
                    ? new[] { F(e.SizeX), F(e.SizeY), F(e.SizeZ) }
                    : null,
                Intensity = (e.Kind == SandboxEntityKind.PainBox || e.Kind == SandboxEntityKind.Emitter) ? D(e.Intensity) : null,
                LiveIntensity = (e.Kind == SandboxEntityKind.PainBox || e.Kind == SandboxEntityKind.Emitter) ? D(_session.GetLiveIntensity(e.Id)) : null,
                Channel = e.Kind == SandboxEntityKind.Emitter ? e.Channel.ToString().ToLowerInvariant() : null,
                Radius = e.Kind == SandboxEntityKind.Emitter ? F(e.Radius) : null,
                Brain = e.Kind == SandboxEntityKind.Fella ? e.Brain.ToString().ToLowerInvariant() : null,
                Restrained = e.Kind == SandboxEntityKind.Fella ? e.Restrained : null,
            });

            if (e.Kind == SandboxEntityKind.Fella && _session.GetFellaState(e.Id) is { } fs)
            {
                uint mask = _session.SeveredJointMask(e.Id);
                var severedLabels = new List<string>();
                for (int ji = 0; ji < plan.Joints.Count && ji < 32; ji++)
                {
                    if ((mask & (1u << ji)) != 0u)
                    {
                        JointDef jd = plan.Joints[ji];
                        severedLabels.Add(FormatSideLabel(jd.Label, jd.Side));
                    }
                }

                fellaPartsByEntity.TryGetValue(e.Id, out BdsPartPoseDto[]? partsArr);
                var partList = new List<BdsPartPoseDto>(plan.Parts.Count);
                if (partsArr is not null)
                {
                    for (int pi = 0; pi < partsArr.Length; pi++)
                    {
                        if (partsArr[pi] is not null) partList.Add(partsArr[pi]);
                    }
                }

                fellaDtos.Add(new BdsFellaDto
                {
                    Id = fs.Id,
                    HandleId = handle,
                    Brain = fs.Brain.ToString().ToLowerInvariant(),
                    Restrained = fs.Restrained,
                    Frozen = fs.Frozen,
                    Pain = D(fs.Pain),
                    Strain = D(fs.Strain),
                    Arousal = D(fs.Arousal),
                    Will = D(fs.Will),
                    Resolve = D(fs.Resolve),
                    AirHunger = D(fs.AirHunger),
                    WillBroken = fs.WillBroken,
                    Breaks = fs.Breaks,
                    Consciousness = D(fs.Consciousness),
                    BloodLoss = D(fs.BloodLoss),
                    Dead = fs.Dead,
                    DeathCause = fs.DeathCause.ToString().ToLowerInvariant(),
                    AirwayLiquid = D(fs.AirwayLiquid),
                    Occlusion = D(fs.Occlusion),
                    LiquidAtAirway = fs.LiquidAtAirway,
                    AirwayBleed = D(fs.AirwayBleed),
                    AirwayOwed = D(fs.AirwayOwed),
                    GoalIndex = fs.GoalIndex,
                    GoalId = fs.GoalId,
                    Pelvis = PointArr(fs.Pelvis),
                    Head = PointArr(fs.Head),
                    HandL = PointArr(fs.HandL),
                    HandR = PointArr(fs.HandR),
                    Wounds = fs.Wounds,
                    Horny = D(fs.Horny),
                    Analgesia = D(fs.Analgesia),
                    Clotting = D(fs.Clotting),
                    SeveredJointMask = mask,
                    SeveredJoints = severedLabels,
                    Parts = partList,
                });
            }
        }

        var jointDtos = new List<BdsJointDto>(joints.Count);
        Span<BodyPoint> ropePtsScratch = stackalloc BodyPoint[SandboxSession.RopeParticles];
        for (int i = 0; i < joints.Count; i++)
        {
            SandboxJointDef j = joints[i];
            float[]? originArr = _session.JointOrigin(j.Id) is { } orig
                ? new[] { F(orig.X), F(orig.Y), F(orig.Z) }
                : null;

            List<float[]>? ropePoints = null;
            if (j.Kind == SandboxJointKind.Rope && _session.TryGetRopePoints(j.Id, ropePtsScratch, out int ptCount))
            {
                ropePoints = new List<float[]>(ptCount);
                for (int pi = 0; pi < ptCount; pi++)
                {
                    ropePoints.Add(PointArr(ropePtsScratch[pi]));
                }
            }

            jointDtos.Add(new BdsJointDto
            {
                Id = j.Id,
                Kind = j.Kind.ToString().ToLowerInvariant(),
                EntityAId = j.EntityAId,
                PartAIndex = j.PartAIndex,
                EntityBId = j.EntityBId,
                PartBIndex = j.PartBIndex,
                Anchor = new[] { F(j.AnchorX), F(j.AnchorY), F(j.AnchorZ) },
                AnchorB = new[] { F(j.AnchorBX), F(j.AnchorBY), F(j.AnchorBZ) },
                Axis = new[] { F(j.AxisX), F(j.AxisY), F(j.AxisZ) },
                BreakForce = float.IsFinite(j.BreakForce) ? j.BreakForce : null,
                BreakTorque = float.IsFinite(j.BreakTorque) ? j.BreakTorque : null,
                RestLength = F(j.RestLength),
                LiveOrigin = originArr,
                RopePoints = ropePoints,
            });
        }

        BloodView bv = _session.BloodView;
        var bloodDto = new BdsBloodDto
        {
            LiveDrops = bv.LiveDrops,
            LiveCap = bv.LiveCap,
            WetCount = bv.WetCount,
            TotalEmitted = D(bv.TotalEmitted),
            TotalBacklog = D(bv.TotalBacklog),
            TotalExpelled = D(bv.TotalExpelled),
            TotalExpelBacklog = D(bv.TotalExpelBacklog),
            StaticPoolCount = _session.StaticBloodPools.Length,
        };

        var payload = new BdsStateDto
        {
            Mode = _session.Mode.ToString().ToLowerInvariant(),
            TickIndex = _session.TickIndex,
            SimTimeS = Math.Round(_session.TickIndex * SandboxSession.TickSeconds, 4),
            SceneName = _sceneName,
            Seed = _seed,
            SelectedEntityId = _selectedEntityId,
            GrabEntityId = _grabEntityId,
            LastActionResult = _lastActionResult,
            Entities = entityDtos,
            Fellas = fellaDtos,
            Joints = jointDtos,
            Blood = bloodDto,
        };

        return JsonSerializer.Serialize(payload, AsciiCompactJsonOptions);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsSession)
        {
            _session.Dispose();
        }
    }

    public static SandboxSceneDef ResolvePreset(string rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey))
        {
            throw new ArgumentException("Preset name cannot be empty.");
        }
        string trimmed = rawKey.Trim();
        string normalized = trimmed.StartsWith("preset:", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : "preset:" + trimmed;

        foreach (SandboxPresetEntry p in SandboxPresets.All)
        {
            if (string.Equals(p.Key, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return p.Build();
            }
        }
        throw new ArgumentException($"Unknown preset '{rawKey}'. Available: empty-floor, pain-box-chamber, office.");
    }

    private static string FormatSideLabel(string label, Side side) =>
        side == Side.Center ? label : $"{label}.{side}";

    private static FellaBrainKind ParseBrainKind(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "office" => FellaBrainKind.Office,
        "chamber" => FellaBrainKind.Chamber,
        "passive" => FellaBrainKind.Passive,
        _ => throw new ArgumentException($"Unknown brain kind '{raw}' (expected office|chamber|passive)."),
    };

    private static SandboxPropShape ParsePropShape(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "box" => SandboxPropShape.Box,
        "sphere" => SandboxPropShape.Sphere,
        "capsule" => SandboxPropShape.Capsule,
        _ => throw new ArgumentException($"Unknown prop shape '{raw}' (expected box|sphere|capsule)."),
    };

    private static Channel ParseChannel(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "audio" => Channel.Audio,
        "visual" => Channel.Visual,
        "interrupt" => Channel.Interrupt,
        _ => throw new ArgumentException($"Unknown channel '{raw}' (expected audio|visual|interrupt)."),
    };

    private static SandboxJointKind ParseJointKind(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "weld" => SandboxJointKind.Weld,
        "revolute" => SandboxJointKind.Revolute,
        "pin" or "spherical" => SandboxJointKind.Pin,
        "rope" => SandboxJointKind.Rope,
        _ => throw new ArgumentException($"Unknown joint kind '{raw}' (expected weld|revolute|pin|rope)."),
    };

    private static bool TryFindProperty(JsonElement root, out JsonElement value, params string[] names)
    {
        foreach (string n in names)
        {
            if (root.TryGetProperty(n, out value)) return true;
        }
        value = default;
        return false;
    }

    private static string? TryGetString(bool hasRoot, JsonElement root, params string[] names)
    {
        if (!hasRoot) return null;
        if (TryFindProperty(root, out JsonElement el, names) && el.ValueKind == JsonValueKind.String)
        {
            string? s = el.GetString();
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }
        return null;
    }

    private static string RequireString(bool hasRoot, JsonElement root, params string[] names)
    {
        return TryGetString(hasRoot, root, names)
            ?? throw new ArgumentException($"Missing required string property '{names[0]}'.");
    }

    private static bool TryGetBool(bool hasRoot, JsonElement root, out bool value, params string[] names)
    {
        value = false;
        if (!hasRoot) return false;
        if (TryFindProperty(root, out JsonElement el, names))
        {
            if (el.ValueKind == JsonValueKind.True) { value = true; return true; }
            if (el.ValueKind == JsonValueKind.False) { value = false; return true; }
        }
        return false;
    }

    private static bool TryGetFloat(bool hasRoot, JsonElement root, out float value, params string[] names)
    {
        value = 0f;
        if (!hasRoot) return false;
        if (TryFindProperty(root, out JsonElement el, names) && el.ValueKind == JsonValueKind.Number)
        {
            value = GetFiniteSingle(el, names[0]);
            return true;
        }
        return false;
    }

    private static bool TryGetDouble(bool hasRoot, JsonElement root, out double value, params string[] names)
    {
        value = 0.0;
        if (!hasRoot) return false;
        if (TryFindProperty(root, out JsonElement el, names) && el.ValueKind == JsonValueKind.Number)
        {
            value = GetFiniteDouble(el, names[0]);
            return true;
        }
        return false;
    }

    private static bool TryGetULong(bool hasRoot, JsonElement root, out ulong value, params string[] names)
    {
        value = 0;
        if (!hasRoot) return false;
        if (TryFindProperty(root, out JsonElement el, names) && el.ValueKind == JsonValueKind.Number)
        {
            return el.TryGetUInt64(out value);
        }
        return false;
    }

    private static (float X, float Y, float Z)? TryGetVec3(bool hasRoot, JsonElement root, params string[] names)
    {
        if (!hasRoot) return null;
        if (!TryFindProperty(root, out JsonElement el, names) || el.ValueKind != JsonValueKind.Array) return null;
        int len = el.GetArrayLength();
        if (len < 3) throw new ArgumentException($"Property '{names[0]}' must be a 3-element array [x,y,z].");
        return (
            GetFiniteSingle(el[0], names[0]),
            GetFiniteSingle(el[1], names[0]),
            GetFiniteSingle(el[2], names[0]));
    }

    private static (float X, float Y, float Z, float W)? TryGetQuat(bool hasRoot, JsonElement root, params string[] names)
    {
        if (!hasRoot) return null;
        if (!TryFindProperty(root, out JsonElement el, names) || el.ValueKind != JsonValueKind.Array) return null;
        int len = el.GetArrayLength();
        if (len < 4) throw new ArgumentException($"Property '{names[0]}' must be a 4-element array [x,y,z,w].");
        return (
            GetFiniteSingle(el[0], names[0]),
            GetFiniteSingle(el[1], names[0]),
            GetFiniteSingle(el[2], names[0]),
            GetFiniteSingle(el[3], names[0]));
    }

    private static float GetFiniteSingle(JsonElement el, string propName)
    {
        float v = el.GetSingle();
        if (!float.IsFinite(v))
        {
            throw new ArgumentException($"Property '{propName}' must be a finite number.");
        }
        return v;
    }

    private static double GetFiniteDouble(JsonElement el, string propName)
    {
        double v = el.GetDouble();
        if (!double.IsFinite(v))
        {
            throw new ArgumentException($"Property '{propName}' must be a finite number.");
        }
        return v;
    }

    private static bool IsFiniteVec(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static float F(float v) => float.IsFinite(v) ? v : 0f;
    private static double D(double v) => double.IsFinite(v) ? v : 0.0;
    private static float[] PointArr(BodyPoint p) => new[] { F(p.X), F(p.Y), F(p.Z) };
    private static Vector3 SanitizeVec(Vector3 v) => new(F(v.X), F(v.Y), F(v.Z));

    private sealed class BdsActionResultDto
    {
        [JsonPropertyName("ok")] public bool Ok { get; set; }
        [JsonPropertyName("action")] public string Action { get; set; } = string.Empty;
        [JsonPropertyName("entity_id")] public string? EntityId { get; set; }
        [JsonPropertyName("joint_id")] public string? JointId { get; set; }
        [JsonPropertyName("message")] public string? Message { get; set; }
        [JsonPropertyName("data")] public object? Data { get; set; }
    }

    private sealed class BdsPartPoseDto
    {
        [JsonPropertyName("index")] public int Index { get; set; }
        [JsonPropertyName("label")] public string Label { get; set; } = string.Empty;
        [JsonPropertyName("position")] public float[] Position { get; set; } = Array.Empty<float>();
        [JsonPropertyName("rotation")] public float[] Rotation { get; set; } = Array.Empty<float>();
    }

    private sealed class BdsEntityDto
    {
        [JsonPropertyName("handle_id")] public ulong HandleId { get; set; }
        [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
        [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
        [JsonPropertyName("kind")] public string Kind { get; set; } = string.Empty;
        [JsonPropertyName("position")] public float[] Position { get; set; } = Array.Empty<float>();
        [JsonPropertyName("rotation")] public float[] Rotation { get; set; } = Array.Empty<float>();
        [JsonPropertyName("frozen")] public bool Frozen { get; set; }
        [JsonPropertyName("shape")] public string? Shape { get; set; }
        [JsonPropertyName("size")] public float[]? Size { get; set; }
        [JsonPropertyName("intensity")] public double? Intensity { get; set; }
        [JsonPropertyName("live_intensity")] public double? LiveIntensity { get; set; }
        [JsonPropertyName("channel")] public string? Channel { get; set; }
        [JsonPropertyName("radius")] public float? Radius { get; set; }
        [JsonPropertyName("brain")] public string? Brain { get; set; }
        [JsonPropertyName("restrained")] public bool? Restrained { get; set; }
    }

    private sealed class BdsFellaDto
    {
        [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
        [JsonPropertyName("handle_id")] public ulong HandleId { get; set; }
        [JsonPropertyName("brain")] public string Brain { get; set; } = string.Empty;
        [JsonPropertyName("restrained")] public bool Restrained { get; set; }
        [JsonPropertyName("frozen")] public bool Frozen { get; set; }
        [JsonPropertyName("pain")] public double Pain { get; set; }
        [JsonPropertyName("strain")] public double Strain { get; set; }
        [JsonPropertyName("arousal")] public double Arousal { get; set; }
        [JsonPropertyName("will")] public double Will { get; set; }
        [JsonPropertyName("resolve")] public double Resolve { get; set; }
        [JsonPropertyName("air_hunger")] public double AirHunger { get; set; }
        [JsonPropertyName("will_broken")] public bool WillBroken { get; set; }
        [JsonPropertyName("breaks")] public int Breaks { get; set; }
        [JsonPropertyName("consciousness")] public double Consciousness { get; set; }
        [JsonPropertyName("blood_loss")] public double BloodLoss { get; set; }
        [JsonPropertyName("dead")] public bool Dead { get; set; }
        [JsonPropertyName("death_cause")] public string DeathCause { get; set; } = string.Empty;
        [JsonPropertyName("airway_liquid")] public double AirwayLiquid { get; set; }
        [JsonPropertyName("occlusion")] public double Occlusion { get; set; }
        [JsonPropertyName("liquid_at_airway")] public bool LiquidAtAirway { get; set; }
        [JsonPropertyName("airway_bleed")] public double AirwayBleed { get; set; }
        [JsonPropertyName("airway_owed")] public double AirwayOwed { get; set; }
        [JsonPropertyName("goal_index")] public int GoalIndex { get; set; }
        [JsonPropertyName("goal_id")] public string GoalId { get; set; } = string.Empty;
        [JsonPropertyName("pelvis")] public float[] Pelvis { get; set; } = Array.Empty<float>();
        [JsonPropertyName("head")] public float[] Head { get; set; } = Array.Empty<float>();
        [JsonPropertyName("hand_l")] public float[] HandL { get; set; } = Array.Empty<float>();
        [JsonPropertyName("hand_r")] public float[] HandR { get; set; } = Array.Empty<float>();
        [JsonPropertyName("wounds")] public int Wounds { get; set; }
        [JsonPropertyName("horny")] public double Horny { get; set; }
        [JsonPropertyName("analgesia")] public double Analgesia { get; set; }
        [JsonPropertyName("clotting")] public double Clotting { get; set; }
        [JsonPropertyName("severed_joint_mask")] public uint SeveredJointMask { get; set; }
        [JsonPropertyName("severed_joints")] public List<string> SeveredJoints { get; set; } = new();
        [JsonPropertyName("parts")] public List<BdsPartPoseDto> Parts { get; set; } = new();
    }

    private sealed class BdsJointDto
    {
        [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
        [JsonPropertyName("kind")] public string Kind { get; set; } = string.Empty;
        [JsonPropertyName("entity_a_id")] public string EntityAId { get; set; } = string.Empty;
        [JsonPropertyName("part_a_index")] public int PartAIndex { get; set; }
        [JsonPropertyName("entity_b_id")] public string? EntityBId { get; set; }
        [JsonPropertyName("part_b_index")] public int? PartBIndex { get; set; }
        [JsonPropertyName("anchor")] public float[] Anchor { get; set; } = Array.Empty<float>();
        [JsonPropertyName("anchor_b")] public float[] AnchorB { get; set; } = Array.Empty<float>();
        [JsonPropertyName("axis")] public float[] Axis { get; set; } = Array.Empty<float>();
        [JsonPropertyName("break_force")] public float? BreakForce { get; set; }
        [JsonPropertyName("break_torque")] public float? BreakTorque { get; set; }
        [JsonPropertyName("rest_length")] public float RestLength { get; set; }
        [JsonPropertyName("live_origin")] public float[]? LiveOrigin { get; set; }
        [JsonPropertyName("rope_points")] public List<float[]>? RopePoints { get; set; }
    }

    private sealed class BdsBloodDto
    {
        [JsonPropertyName("live_drops")] public int LiveDrops { get; set; }
        [JsonPropertyName("live_cap")] public int LiveCap { get; set; }
        [JsonPropertyName("wet_count")] public int WetCount { get; set; }
        [JsonPropertyName("total_emitted")] public double TotalEmitted { get; set; }
        [JsonPropertyName("total_backlog")] public double TotalBacklog { get; set; }
        [JsonPropertyName("total_expelled")] public double TotalExpelled { get; set; }
        [JsonPropertyName("total_expel_backlog")] public double TotalExpelBacklog { get; set; }
        [JsonPropertyName("static_pool_count")] public int StaticPoolCount { get; set; }
    }

    private sealed class BdsStateDto
    {
        [JsonPropertyName("mode")] public string Mode { get; set; } = string.Empty;
        [JsonPropertyName("tick_index")] public long TickIndex { get; set; }
        [JsonPropertyName("sim_time_s")] public double SimTimeS { get; set; }
        [JsonPropertyName("scene_name")] public string SceneName { get; set; } = string.Empty;
        [JsonPropertyName("seed")] public ulong Seed { get; set; }
        [JsonPropertyName("selected_entity_id")] public string? SelectedEntityId { get; set; }
        [JsonPropertyName("grab_entity_id")] public string? GrabEntityId { get; set; }
        [JsonPropertyName("last_action_result")] public BdsActionResultDto? LastActionResult { get; set; }
        [JsonPropertyName("entities")] public List<BdsEntityDto> Entities { get; set; } = new();
        [JsonPropertyName("fellas")] public List<BdsFellaDto> Fellas { get; set; } = new();
        [JsonPropertyName("joints")] public List<BdsJointDto> Joints { get; set; } = new();
        [JsonPropertyName("blood")] public BdsBloodDto Blood { get; set; } = new();
    }
}
