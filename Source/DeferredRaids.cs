using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using LudeonTK;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace DeferredRaidGeneration
{
    [StaticConstructorOnStartup]
    public static class Startup
    {
        static Startup()
        {
            var harmony = new Harmony("ifchen0.deferredraidgeneration");
            // Only the flush before saving is always applied; everything else belongs to a feature that can be switched off.
            harmony.PatchAllUncategorized(typeof(Startup).Assembly);
            Features.Apply(harmony, DeferredRaidGenerationMod.Settings);
            BreakingNewsCompat.Init();
        }
    }

    /// <summary>
    /// Breaking News' "mechanoid advance" turns the next enemy raid into a mechanoid raid, but only while the raid has
    /// no faction yet (IncidentWorker_Raid.TryExecuteWorker prefix). Planning a deferred raid resolves the faction
    /// first, so the boost would be used up without effect; such raids are left to vanilla while the boost is active.
    /// </summary>
    public static class BreakingNewsCompat
    {
        private static PropertyInfo instance;
        private static PropertyInfo mechRaidBoostActive;

        public static void Init()
        {
            Type component = AccessTools.TypeByName("BreakingNews.GameComponent_BreakingNews");
            if (component == null)
                return;
            instance = AccessTools.Property(component, "Instance");
            mechRaidBoostActive = AccessTools.Property(component, "MechRaidBoostActive");
        }

        /// <summary>True when Breaking News would still change the faction of this enemy raid.</summary>
        public static bool WantsRaidFaction(IncidentWorker worker, IncidentParms parms)
        {
            if (instance == null || mechRaidBoostActive == null || parms.faction != null || worker.def?.defName != "RaidEnemy")
                return false;
            object component = instance.GetValue(null);
            return component != null && (bool)mechRaidBoostActive.GetValue(component);
        }
    }

    /// <summary>
    /// World Domination 2.0 fights caravan interceptions and camp clashes on a temporary map with its own tracker
    /// component. The raid sent there is exempted from WD's storyteller raid gate only by a flag that is set while the
    /// incident runs, and the tracker declares victory once no enemy is on the map some ticks after the fight started.
    /// A deferred replay would miss the flag and could arrive after that check, so these maps are left to vanilla.
    /// The game adds the tracker to every map, so only a map whose tracker reports a pending interception raid or an
    /// active encounter counts.
    /// </summary>
    public static class WorldDominationCompat
    {
        private static readonly Type ClashTracker = AccessTools.TypeByName("TSA_WorldDomination.WD_MapComponent_CaravanClash");
        private static readonly PropertyInfo EncounterBusy = ClashTracker == null ? null : AccessTools.Property(ClashTracker, "ShouldSkipExternalRaidSteering");

        /// <summary>True when the map is hosting a World Domination clash encounter.</summary>
        public static bool IsClashMap(Map map)
        {
            if (ClashTracker == null)
                return false;
            List<MapComponent> components = map.components;
            for (int i = 0; i < components.Count; i++)
            {
                MapComponent component = components[i];
                if (component.GetType() != ClashTracker)
                    continue;
                // Without the property (another WD version) stay on the safe side and leave the raid to vanilla.
                return EncounterBusy == null || (bool)EncounterBusy.GetValue(component);
            }
            return false;
        }
    }

    /// <summary>
    /// A group of pawns that is generated one at a time over several seconds, then handed to the code that would
    /// normally have generated them all at once.
    /// </summary>
    public abstract class PendingGeneration
    {
        public readonly List<Pawn> Generated = new List<Pawn>();
        public int Next;
        public int Steps;
        public double StepMsTotal;
        public double StepMsMax;
        public float CameraWaitSeconds;
        public float StartTime = Time.realtimeSinceStartup;
        public bool Failed;

        public abstract int Count { get; }
        public abstract string Label { get; }
        public bool Done => Failed || Next >= Count;

        /// <summary>False when the target no longer exists; the pawns are then released unused.</summary>
        public abstract bool StillValid { get; }

        protected abstract Pawn GeneratePawn(int index);

        /// <summary>Runs the original code, which picks up the pre-generated pawns.</summary>
        public abstract void Execute();

        /// <summary>Called after a generation that no longer qualifies has released its pawns.</summary>
        public virtual void Dropped()
        {
        }

        public void GenerateNext()
        {
            int index = Next++;
            try
            {
                Pawn pawn = GeneratePawn(index);
                if (pawn != null)
                    Generated.Add(pawn);
            }
            catch (Exception e)
            {
                // Fall back to generating the whole group normally.
                Log.Error($"[DeferredRaidGeneration] Pawn generation failed for {Label}, it will be generated normally: " + e);
                Failed = true;
            }
        }
    }

    /// <summary>A raid (enemy or friendly) whose composition has been decided by the vanilla raid code.</summary>
    public class PendingRaid : PendingGeneration
    {
        public IncidentWorker Worker;
        public IncidentParms Parms;
        public PawnGroupMakerParms GroupParms;
        public List<PawnGenOptionWithXenotype> Options;

        public override int Count => Options.Count;
        public override string Label => Worker.def.defName;
        /// <summary>
        /// Besides the map still existing, an enemy raid needs its faction to still qualify the way
        /// IncidentWorker_RaidEnemy.TryResolveRaidFaction checks it; otherwise the replay would silently switch to
        /// another faction and generate everything again. A faction that made peace meanwhile simply does not come.
        /// Friendly help is dropped the same way once its faction turned hostile, or it would arrive as allies and attack.
        /// </summary>
        public override bool StillValid
        {
            get
            {
                if (!(Parms.target is Map map) || !Find.Maps.Contains(map))
                    return false;
                if (Worker is IncidentWorker_RaidEnemy
                    && !(Parms.faction != null && Parms.faction.HostileTo(Faction.OfPlayer) && (!Parms.faction.deactivated || Parms.forced)))
                    return false;
                if (Worker is IncidentWorker_RaidFriendly && (Parms.faction == null || Parms.faction.HostileTo(Faction.OfPlayer)))
                    return false;
                return true;
            }
        }

        /// <summary>Same request PawnGroupKindWorker_Normal.GeneratePawns builds.</summary>
        protected override Pawn GeneratePawn(int index)
        {
            PawnGroupMakerParms parms = GroupParms;
            PawnGenOptionWithXenotype item = Options[index];
            bool allowFood = parms.raidStrategy == null || parms.raidStrategy.pawnsCanBringFood
                || (parms.faction != null && !parms.faction.HostileTo(Faction.OfPlayer));
            List<Pawn> generated = Generated;
            Predicate<Pawn> validator = parms.raidStrategy != null
                ? (Predicate<Pawn>)(p => parms.raidStrategy.Worker.CanUsePawn(parms.points, p, generated))
                : null;
            var request = new PawnGenerationRequest(item.Option.kind, parms.faction, PawnGenerationContext.NonPlayer, parms.tile,
                forceGenerateNewPawn: false, allowDead: false, parms.faction.deactivated, canGeneratePawnRelations: true,
                mustBeCapableOfViolence: true, 1f, forceAddFreeWarmLayerIfNeeded: false, allowGay: true, allowPregnant: true,
                allowFood, allowAddictions: true, parms.inhabitants, certainlyBeenInCryptosleep: false,
                forceRedressWorldPawnIfFormerColonist: false, worldPawnFactionDoesntMatter: false, 0f, 0f, null, 1f, null,
                validator, null, null, null, null, null, null, null, null, null, parms.ideo, forceNoIdeo: false,
                forceNoBackstory: false, forbidAnyTitle: false, forceDead: false, null, null, item.Xenotype);
            if (parms.raidAgeRestriction != null && parms.raidAgeRestriction.Worker.ShouldApplyToKind(item.Option.kind))
            {
                request.BiologicalAgeRange = parms.raidAgeRestriction.ageRange;
                request.AllowedDevelopmentalStages = parms.raidAgeRestriction.developmentStage;
            }
            if (item.Option.kind.pawnGroupDevelopmentStage.HasValue)
                request.AllowedDevelopmentalStages = item.Option.kind.pawnGroupDevelopmentStage.Value;
            if (!Find.Storyteller.difficulty.ChildRaidersAllowed && parms.faction != null && parms.faction.HostileTo(Faction.OfPlayer))
                request.AllowedDevelopmentalStages = DevelopmentalStage.Adult;
            return PawnGenerator.GeneratePawn(request);
        }

        public override void Execute()
        {
            DeferredRaids.ReplayingRaid = this;
            int before = Generated.Count;
            bool result;
            try
            {
                result = Worker.TryExecute(Parms);
            }
            finally
            {
                DeferredRaids.ReplayingRaid = null;
            }
            // Vanilla gives up silently at several points (no spawn center, no pawns), and the raid is then lost.
            if (Prefs.DevMode && (!result || Generated.Count == before))
            {
                var probe = (IncidentParms)CloneMethod.Invoke(Parms, null);
                probe.spawnCenter = IntVec3.Invalid;
                bool center = probe.raidArrivalMode?.Worker.TryResolveRaidSpawnCenter(probe) == true;
                Log.Warning($"[DeferredRaidGeneration] Replay of {Label} returned {result}: map {(Parms.target as Map)?.ToString() ?? "none"}, "
                    + $"pawns handed over {(Generated.Count == 0 ? "yes" : $"no ({Generated.Count} left)")}, spawn center now {(center ? "found" : "NOT found")}, "
                    + $"faction {Parms.faction}, {Parms.raidStrategy?.defName}/{Parms.raidArrivalMode?.defName}, forced {Parms.forced}.");
            }
        }

        private static readonly MethodInfo CloneMethod = AccessTools.Method(typeof(object), "MemberwiseClone");
    }

    /// <summary>
    /// A Dynamic Diplomacy conquest arena (IncidentWorker_NPCConquest.InitArenaMap). Its pawns are generated with
    /// PawnGenerator.GeneratePawn(kind, faction) as DD does; the map itself is still generated when the arena starts.
    /// </summary>
    public class PendingArena : PendingGeneration
    {
        public MethodInfo InitArenaMap;
        public object[] Args;
        public List<KeyValuePair<PawnKindDef, Faction>> Kinds;

        public override int Count => Kinds.Count;
        public override string Label => "NPC conquest arena";
        public override bool StillValid => Args[0] is WorldObject parent && !parent.Destroyed;

        protected override Pawn GeneratePawn(int index) => PawnGenerator.GeneratePawn(Kinds[index].Key, Kinds[index].Value);

        public override void Execute()
        {
            DeferredRaids.ReplayingArena = this;
            try
            {
                InitArenaMap.Invoke(null, Args);
            }
            finally
            {
                DeferredRaids.ReplayingArena = null;
            }
        }
    }

    /// <summary>
    /// Large groups of pawns (enemy and friendly raids, Dynamic Diplomacy arenas) are split in two: when the event
    /// fires, what to generate is decided exactly as the original code would, then the pawns are generated one at a
    /// time (SecondsPerPawn each, about MaxSeconds in total at most) while the game keeps running. When all pawns exist the original code runs again
    /// ("replay") and the pre-generated pawns are handed to it instead of generating new ones, so arrival, letter,
    /// lords and loot are all unchanged.
    /// </summary>
    public class DeferredRaids : GameComponent
    {
        public const int MinPawnsToDefer = 5;
        // Pawns are generated one at a time, SecondsPerPawn of real time apart, so a group is delayed in proportion to
        // its size, but by at most MaxSeconds (set in the mod settings). After a step that took t ms the next one also
        // waits at least IdleFactor * t ms, so a slow step is never followed directly by another one.
        private const float SecondsPerPawn = 0.25f;
        private static float MaxSeconds => DeferredRaidGenerationMod.Settings.MaxSeconds;
        private const float IdleFactor = 2f;
        // While the player moves or zooms the camera, steps wait until it has been still for CameraStillSeconds, so
        // the hitch does not land in the middle of a pan; a group is held back by at most MaxCameraWaitSeconds.
        private const float CameraStillSeconds = 0.4f;
        private const float MaxCameraWaitSeconds = 10f;

        private static readonly AccessTools.FieldRef<CameraDriver, Vector3> CameraRootPos = AccessTools.FieldRefAccess<CameraDriver, Vector3>("rootPos");
        public static bool CameraWaitDisabled;

        private static readonly MethodInfo ResolveRaidPoints = AccessTools.Method(typeof(IncidentWorker_Raid), "ResolveRaidPoints");
        private static readonly MethodInfo TryResolveRaidFaction = AccessTools.Method(typeof(IncidentWorker_Raid), "TryResolveRaidFaction");
        private static readonly MethodInfo CloneMethod = AccessTools.Method(typeof(object), "MemberwiseClone");

        private readonly List<PendingGeneration> pending = new List<PendingGeneration>();

        public bool HasPending => pending.Count > 0 || StaggeredArrivals.HasPending;
        private float nextStepTime;
        // Pawn generated in the last step whose graphics are built in the next frame, so the two costs never share a frame.
        private Pawn warmNext;
        private PendingGeneration finishNext;
        private Vector3 lastCameraPos;
        private float lastCameraSize;
        private float lastCameraMoveTime;
        private float lastUpdateTime;

        /// <summary>Set while a finished raid is being replayed through the vanilla incident code.</summary>
        public static PendingRaid ReplayingRaid;
        /// <summary>Set while a finished Dynamic Diplomacy arena is being replayed.</summary>
        public static PendingArena ReplayingArena;

        public static bool AnyReplaying => ReplayingRaid != null || ReplayingArena != null || DeferredQuests.Replaying != null;

        // The lord sends every pawn to look for its first job in the same tick it is created. During a replay that
        // job search is postponed and spread over the next StaggerTicks ticks with a short wait job instead.
        private const int StaggerTicks = 30;
        public static HashSet<Pawn> ReplayPawns;
        public static readonly List<Pawn> Staggered = new List<Pawn>();

        /// <summary>Pawns whose memories mention any replayed pawn; built on first use during a replay.</summary>
        public static List<Pawn> DiedThoughtHolders;

        public static DeferredRaids Instance => Current.Game?.GetComponent<DeferredRaids>();

        /// <summary>Debug switch for A/B tests against vanilla behaviour; not saved.</summary>
        public static bool Disabled;

        [DebugAction("Deferred Raid Generation", "Toggle deferral (A/B test)", allowedGameStates = AllowedGameStates.Playing)]
        private static void ToggleDeferral()
        {
            Disabled = !Disabled;
            Messages.Message(Disabled ? "Deferred Raid Generation: OFF (vanilla generation)." : "Deferred Raid Generation: ON.",
                MessageTypeDefOf.NeutralEvent, false);
        }

        // Lists this mod has put into the static PawnGroupKindWorker.pawnsBeingGeneratedNow. They must not survive into
        // another game (load or new game while a group is pending), or that game would see the old game's pawns.
        private static readonly List<List<Pawn>> registered = new List<List<Pawn>>();

        public DeferredRaids(Game game)
        {
            foreach (List<Pawn> list in registered)
                PawnGroupKindWorker.pawnsBeingGeneratedNow.Remove(list);
            registered.Clear();
            ReplayingRaid = null;
            ReplayingArena = null;
            DeferredQuests.Replaying = null;
            ReplayPawns = null;
            DiedThoughtHolders = null;
            Staggered.Clear();
            StaggeredArrivals.Clear();
            UnspawnedCache.Clear();
            StealValueCache.Clear();
            PawnRenderWarmup.Clear();
        }

        /// <summary>
        /// Decides whether this incident execution should be deferred, and if so queues it.
        /// Returns false to let vanilla run it immediately.
        /// </summary>
        public bool TryDefer(IncidentWorker worker, IncidentParms parms)
        {
            Type type = worker.GetType();
            if (type != typeof(IncidentWorker_RaidEnemy) && type != typeof(IncidentWorker_RaidFriendly))
                return false;
            if (Disabled)
                return Skip(worker, "deferral switched off (debug action)");
            if (AnyReplaying)
                return false;
            if (!(parms.target is Map map))
                return Skip(worker, "target is not a map");
            // A quest tag is put on the raid's lord for the quest to track; it must exist when the incident returns.
            if (!parms.questTag.NullOrEmpty())
                return Skip(worker, "quest-tagged raid");
            if (parms.pawnKind != null || parms.pawnGroups != null || parms.controllerPawn != null)
                return Skip(worker, "pawns already chosen by the caller");
            // Quest raids (QuestPart_Incident) only use the quest for the letter, but the caller clears parms.target
            // right after TryExecute returns, so the deferred raid keeps its own copy.
            if (parms.quest != null)
                parms = (IncidentParms)CloneMethod.Invoke(parms, null);
            if (worker.def.requireColonistsPresent && map.mapPawns.FreeColonistsSpawnedCount == 0)
                return Skip(worker, "no colonists on the map");
            if (WorldDominationCompat.IsClashMap(map))
                return Skip(worker, "World Domination clash map");
            if (BreakingNewsCompat.WantsRaidFaction(worker, parms))
                return Skip(worker, "Breaking News mechanoid advance is active");

            // Vanilla re-rolls the child-raid restriction every time it runs, so a raid that is handed back to vanilla
            // must not keep the one rolled while planning, or the chance of a child raid would be rolled twice.
            RaidAgeRestrictionDef originalAgeRestriction = parms.raidAgeRestriction;
            PendingRaid raid = null;
            string reason = null;
            try
            {
                raid = Plan(worker, parms, out reason);
            }
            finally
            {
                if (raid == null || raid.Options.Count < MinPawnsToDefer)
                    parms.raidAgeRestriction = originalAgeRestriction;
            }
            if (raid == null)
                return Skip(worker, reason);
            if (raid.Options.Count < MinPawnsToDefer)
                return Skip(worker, $"only {raid.Options.Count} pawns");

            Enqueue(raid);
            if (Features.LogDiagnostics)
                Log.Message($"[DeferredRaidGeneration] Deferred {worker.def.defName}: {raid.Count} pawns of {parms.faction}, {parms.raidStrategy?.defName}/{parms.raidArrivalMode?.defName}.");
            Patch_MapPawns_AllPawnsUnspawned.ResetStats();
            return true;
        }

        /// <summary>Logs in dev mode why a raid runs immediately; always returns false.</summary>
        private static bool Skip(IncidentWorker worker, string reason)
        {
            if (Features.LogDiagnostics)
                Log.Message($"[DeferredRaidGeneration] {worker.def.defName} not deferred: {reason}.");
            return false;
        }

        public void Enqueue(PendingGeneration generation)
        {
            pending.Add(generation);
            // Lets name and relation checks of other pawns being generated see these pawns, as they would in vanilla.
            PawnGroupKindWorker.pawnsBeingGeneratedNow.Add(generation.Generated);
            registered.Add(generation.Generated);
        }

        /// <summary>
        /// Resolves the raid the same way IncidentWorker_Raid.TryGenerateRaidInfo does up to pawn generation.
        /// The resolved values stay in parms, so the replay skips re-resolving them.
        /// </summary>
        private static PendingRaid Plan(IncidentWorker worker, IncidentParms parms, out string reason)
        {
            reason = null;
            var raidWorker = (IncidentWorker_Raid)worker;
            PawnGroupKindDef groupKind = parms.pawnGroupKind ?? PawnGroupKindDefOf.Combat;
            ResolveRaidPoints.Invoke(raidWorker, new object[] { parms });
            if (!(bool)TryResolveRaidFaction.Invoke(raidWorker, new object[] { parms }))
            {
                reason = "no faction";
                return null;
            }
            raidWorker.ResolveRaidStrategy(parms, groupKind);
            if (parms.raidArrivalMode == null && !raidWorker.TryResolveRaidArriveMode(parms))
            {
                reason = "no arrival mode";
                return null;
            }
            raidWorker.ResolveRaidAgeRestriction(parms);

            // Strategies that generate their own threats (sieges with mortars, mech clusters, ...) are left to vanilla.
            Type strategyType = parms.raidStrategy.Worker.GetType();
            if (Declares(strategyType, nameof(RaidStrategyWorker.SpawnThreats), typeof(RaidStrategyWorker))
                || Declares(strategyType, nameof(RaidStrategyWorker.TryGenerateThreats), typeof(RaidStrategyWorker)))
            {
                reason = $"strategy {parms.raidStrategy.defName} generates its own threats";
                return null;
            }

            // Vanilla fails the incident when no spawn center is found; check that now, since the caller is told the
            // raid succeeded as soon as it is queued. Done on a copy because some arrival modes cannot resolve twice
            // (EmergeFromWater returns false once spawnCenter is set); the replay resolves it again for the map as it
            // is then. CenterDrop may fall back to EdgeDrop, which also changes the points, so that change is kept.
            var probe = (IncidentParms)CloneMethod.Invoke(parms, null);
            if (!probe.raidArrivalMode.Worker.TryResolveRaidSpawnCenter(probe))
            {
                reason = $"no spawn center for {parms.raidArrivalMode.defName}";
                return null;
            }
            parms.raidArrivalMode = probe.raidArrivalMode;

            PawnGroupMakerParms groupParms = IncidentParmsUtility.GetDefaultPawnGroupMakerParms(groupKind, parms);
            groupParms.points = IncidentWorker_Raid.AdjustedRaidPoints(parms.points, parms.raidArrivalMode, parms.raidStrategy,
                parms.faction, groupKind, parms.target, parms.raidAgeRestriction);
            if (parms.faction.def.pawnGroupMakers.NullOrEmpty()
                || !PawnGroupMakerUtility.TryGetRandomPawnGroupMaker(groupParms, out PawnGroupMaker groupMaker, groupParms.ignoreGroupCommonality)
                || groupMaker.kindDef.Worker.GetType() != typeof(PawnGroupKindWorker_Normal)
                || !groupMaker.kindDef.Worker.CanGenerateFrom(groupParms, groupMaker))
            {
                reason = $"no plain group maker for {parms.faction}";
                return null;
            }

            return new PendingRaid
            {
                Worker = worker,
                Parms = parms,
                GroupParms = groupParms,
                Options = PawnGroupMakerUtility.ChoosePawnGenOptionsByPoints(groupParms.points, groupMaker.options, groupParms).ToList(),
            };
        }

        private static bool Declares(Type type, string method, Type baseType)
        {
            for (Type t = type; t != null && t != baseType; t = t.BaseType)
                if (t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Any(m => m.Name == method))
                    return true;
            return false;
        }

        [DebugAction("Deferred Raid Generation", "Toggle camera wait (A/B test)", allowedGameStates = AllowedGameStates.Playing)]
        private static void ToggleCameraWait()
        {
            CameraWaitDisabled = !CameraWaitDisabled;
            Messages.Message(CameraWaitDisabled ? "Camera wait: OFF." : "Camera wait: ON.", MessageTypeDefOf.NeutralEvent, false);
        }

        /// <summary>True while the camera is moving or zooming, or has only just stopped.</summary>
        private bool CameraBusy(float now)
        {
            CameraDriver camera = Find.CameraDriver;
            if (camera == null || CameraWaitDisabled)
                return false;
            Vector3 pos = CameraRootPos(camera);
            float size = camera.RootSize;
            if ((pos - lastCameraPos).sqrMagnitude > 0.0001f || Math.Abs(size - lastCameraSize) > 0.001f)
                lastCameraMoveTime = now;
            lastCameraPos = pos;
            lastCameraSize = size;
            return now - lastCameraMoveTime < CameraStillSeconds;
        }

        public override void GameComponentUpdate()
        {
            float now = Time.realtimeSinceStartup;
            float frameSeconds = Math.Min(now - lastUpdateTime, 0.5f);
            lastUpdateTime = now;
            bool cameraBusy = CameraBusy(now);
            if (pending.Count > 0 && cameraBusy && now >= nextStepTime && pending[0].CameraWaitSeconds < MaxCameraWaitSeconds)
            {
                pending[0].CameraWaitSeconds += frameSeconds;
                return;
            }
            // Quest pawns joining one per frame come first; they already exist and only need to walk in.
            if (!LongEventHandler.AnyEventNowOrWaiting && StaggeredArrivals.Step())
                return;
            if (warmNext != null && !LongEventHandler.AnyEventNowOrWaiting)
            {
                if (!warmNext.Destroyed)
                    PawnRenderWarmup.Warm(warmNext);
                warmNext = null;
                return;
            }
            if (finishNext != null && !LongEventHandler.AnyEventNowOrWaiting)
            {
                PendingGeneration done = finishNext;
                finishNext = null;
                Finish(done);
                return;
            }
            if (pending.Count == 0 || Time.realtimeSinceStartup < nextStepTime || LongEventHandler.AnyEventNowOrWaiting)
                return;
            PendingGeneration generation = pending[0];
            float stepStart = Time.realtimeSinceStartup;
            var watch = Stopwatch.StartNew();
            int before = generation.Generated.Count;
            UnspawnedCache.BeginStep();
            try
            {
                generation.GenerateNext();
            }
            finally
            {
                UnspawnedCache.EndStep();
            }
            // Build its graphics ahead of arrival too, or every pawn of the group builds them in the frame it is first seen.
            if (generation.Generated.Count > before)
                warmNext = generation.Generated[generation.Generated.Count - 1];
            // Measured from the start of the step, so the step's own time is part of the interval and the total
            // stays close to MaxSeconds; a slow step still gets IdleFactor times its own duration of rest.
            float interval = Math.Min(SecondsPerPawn, MaxSeconds / Math.Max(1, generation.Count));
            nextStepTime = stepStart + Math.Max(interval, (float)watch.Elapsed.TotalSeconds * (1f + IdleFactor));
            double ms = watch.Elapsed.TotalMilliseconds;
            generation.Steps++;
            generation.StepMsTotal += ms;
            generation.StepMsMax = Math.Max(generation.StepMsMax, ms);
            // The last pawn's warmup and the replay each get a frame of their own instead of piling onto this step.
            if (generation.Done)
                finishNext = generation;
        }

        private void Finish(PendingGeneration generation)
        {
            pending.Remove(generation);
            PawnGroupKindWorker.pawnsBeingGeneratedNow.Remove(generation.Generated);
            registered.Remove(generation.Generated);
            if (!generation.StillValid)
            {
                if (Features.LogDiagnostics)
                    Log.Message($"[DeferredRaidGeneration] Dropped {generation.Label}: its map or faction no longer qualifies.");
                ReleaseUnused(generation);
                generation.Dropped();
                return;
            }
            if (generation.Failed)
                ReleaseUnused(generation);
            if (Features.LogDiagnostics && generation.Steps > 0)
                Log.Message($"[DeferredRaidGeneration] Generated {generation.Generated.Count} pawns for {generation.Label} in {generation.Steps} steps over {Time.realtimeSinceStartup - generation.StartTime:F1} s; step avg {generation.StepMsTotal / generation.Steps:F1} ms, max {generation.StepMsMax:F1} ms; waited {generation.CameraWaitSeconds:F1} s for the camera; {Patch_MapPawns_AllPawnsUnspawned.Report()}.");
            ReplayPawns = new HashSet<Pawn>(generation.Generated);
            DiedThoughtHolders = null;
            Staggered.Clear();
            // ReleaseUnused clears Generated, so keep a copy to count the arrivals afterwards.
            List<Pawn> generated = Features.LogDiagnostics ? generation.Generated.ToList() : null;
            var watch = Stopwatch.StartNew();
            try
            {
                generation.Execute();
                StartStaggeredWaits();
            }
            catch (Exception e)
            {
                Log.Error($"[DeferredRaidGeneration] Exception while executing deferred {generation.Label}: " + e);
            }
            finally
            {
                ReplayPawns = null;
                DiedThoughtHolders = null;
                Staggered.Clear();
                ReleaseUnused(generation);
            }
            // Drop pod arrivals are still inside the incoming pods here, so count pawns whose holder is spawned too.
            if (Features.LogDiagnostics)
                Log.Message($"[DeferredRaidGeneration] Executed {generation.Label} in {watch.Elapsed.TotalMilliseconds:F0} ms; "
                    + $"{generated.Count(p => p.SpawnedOrAnyParentSpawned && p.Drawer.renderer.renderTree.Resolved)} of {generated.Count(p => p.SpawnedOrAnyParentSpawned)} arrived pawns "
                    + $"({generated.Count(p => !p.Spawned && p.SpawnedOrAnyParentSpawned)} still in drop pods) have graphics built.");
        }

        internal static void StartStaggeredWaits()
        {
            foreach (Pawn pawn in Staggered)
            {
                if (!pawn.Spawned || pawn.Dead || pawn.jobs == null || pawn.jobs.curJob != null)
                    continue;
                Job wait = JobMaker.MakeJob(JobDefOf.Wait);
                wait.expiryInterval = Rand.RangeInclusive(1, StaggerTicks);
                pawn.jobs.StartJob(wait);
            }
        }

        /// <summary>Pawns that did not end up being used are handed to the world pawn system like any discarded pawn.</summary>
        private static void ReleaseUnused(PendingGeneration generation)
        {
            foreach (Pawn p in generation.Generated)
            {
                if (p.Spawned || p.Destroyed || p.Discarded || p.ParentHolder != null && !(p.ParentHolder is WorldPawns) || Find.WorldPawns.Contains(p))
                    continue;
                Find.WorldPawns.PassToWorld(p, PawnDiscardDecideMode.Decide);
            }
            generation.Generated.Clear();
        }

        /// <summary>Generates and executes everything still pending, synchronously (used before saving).</summary>
        public void FlushAll()
        {
            // A generation waiting for its replay frame is still first in pending and gets finished below.
            finishNext = null;
            while (pending.Count > 0)
            {
                PendingGeneration generation = pending[0];
                while (!generation.Done)
                    generation.GenerateNext();
                Finish(generation);
            }
        }
    }

    [HarmonyPatchCategory(Features.RaidDeferral)]
    [HarmonyPatch(typeof(IncidentWorker), nameof(IncidentWorker.TryExecute))]
    public static class Patch_IncidentWorker_TryExecute
    {
        public static bool Prefix(IncidentWorker __instance, IncidentParms parms, ref bool __result)
        {
            DeferredRaids component = DeferredRaids.Instance;
            if (component == null)
                return true;
            try
            {
                if (!component.TryDefer(__instance, parms))
                    return true;
            }
            catch (Exception e)
            {
                Log.Error("[DeferredRaidGeneration] Could not defer raid, running it normally: " + e);
                return true;
            }
            __result = true;
            return false;
        }
    }

    /// <summary>During a replay, hands the pre-generated pawns to the group worker instead of generating new ones.</summary>
    [HarmonyPatchCategory(Features.RaidDeferral)]
    [HarmonyPatch(typeof(PawnGroupKindWorker_Normal), "GeneratePawns",
        typeof(PawnGroupMakerParms), typeof(PawnGroupMaker), typeof(List<Pawn>), typeof(bool))]
    public static class Patch_PawnGroupKindWorker_Normal_GeneratePawns
    {
        public static bool Prefix(PawnGroupMakerParms parms, List<Pawn> outPawns)
        {
            PendingRaid raid = DeferredRaids.ReplayingRaid;
            if (raid == null || raid.Generated.Count == 0 || parms.faction != raid.GroupParms.faction)
                return true;
            for (int i = 0; i < raid.Generated.Count; i++)
            {
                Pawn pawn = raid.Generated[i];
                if (parms.forceOneDowned && i == 0)
                {
                    pawn.health.forceDowned = true;
                    if (pawn.guest != null)
                        pawn.guest.Recruitable = true;
                    pawn.mindState.canFleeIndividual = false;
                }
                outPawns.Add(pawn);
            }
            raid.Generated.Clear();
            return false;
        }
    }

    /// <summary>
    /// RaidEnemy re-rolls the child-raid restriction every time it runs; the replay must keep the one decided when the
    /// raid was planned, since the pawns were generated for it.
    /// </summary>
    [HarmonyPatchCategory(Features.RaidDeferral)]
    [HarmonyPatch(typeof(IncidentWorker_RaidEnemy), nameof(IncidentWorker_RaidEnemy.ResolveRaidAgeRestriction))]
    public static class Patch_IncidentWorker_RaidEnemy_ResolveRaidAgeRestriction
    {
        public static bool Prefix() => DeferredRaids.ReplayingRaid == null;
    }

    /// <summary>
    /// When the replayed group's lord interrupts a pawn's job to apply its duty, end the job without immediately
    /// searching for a new one; StartStaggeredWaits then gives the pawn a short wait so the searches are spread out.
    /// </summary>
    [HarmonyPatchCategory(Features.ArrivalSmoothing)]
    [HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.EndCurrentJob))]
    public static class Patch_Pawn_JobTracker_EndCurrentJob
    {
        public static void Prefix(Pawn ___pawn, ref bool startNewJob)
        {
            if (startNewJob && DeferredRaids.ReplayPawns != null && DeferredRaids.ReplayPawns.Contains(___pawn))
            {
                startNewJob = false;
                DeferredRaids.Staggered.Add(___pawn);
            }
        }
    }

    /// <summary>
    /// Pawn generation lists every pawn in the world many times per pawn (unique names, relation candidates); for each
    /// map that includes walking every thing holder to find pawns inside containers. Nothing enters or leaves map
    /// containers while pawns are being generated, so inside any generation scope (one pawn, or a whole pawn group
    /// such as a caravan) that walk is done once per map and replayed into the vanilla result buffer. Applies to all
    /// pawn generation, deferred or not.
    /// </summary>
    public static class UnspawnedCache
    {
        // Deferred generation steps share the walk for up to this long, so it is not repeated for every pawn.
        private const float StepReuseSeconds = 1f;

        private static int depth;
        private static readonly Dictionary<MapPawns, List<Pawn>> cache = new Dictionary<MapPawns, List<Pawn>>();
        private static bool inStep;
        private static float filledAt;
        private static int checkedTick;

        public static bool Active => depth > 0;

        public static void Enter()
        {
            if (depth++ == 0 && !inStep)
                cache.Clear();
        }

        public static void Exit()
        {
            if (depth > 0)
                depth--;
            if (depth == 0 && !inStep)
                cache.Clear();
        }

        /// <summary>
        /// Starts a deferred generation step, which may reuse the walk of a step under a second ago. The game ticks
        /// between steps, so pawns that have since spawned (left a cryptosleep casket or transporter) or been
        /// destroyed are pruned from a reused walk; pawns newly put into a container are only missed until it expires.
        /// </summary>
        public static void BeginStep()
        {
            if (Time.realtimeSinceStartup - filledAt > StepReuseSeconds)
                cache.Clear();
            else if (Find.TickManager.TicksGame != checkedTick)
            {
                foreach (List<Pawn> pawns in cache.Values)
                    pawns.RemoveAll(p => p.Spawned || p.Destroyed || p.Discarded);
            }
            checkedTick = Find.TickManager.TicksGame;
            inStep = true;
        }

        public static void EndStep() => inStep = false;

        public static void Clear()
        {
            depth = 0;
            inStep = false;
            cache.Clear();
        }

        public static bool TryGet(MapPawns mapPawns, out List<Pawn> pawns) => cache.TryGetValue(mapPawns, out pawns);

        public static void Store(MapPawns mapPawns, List<Pawn> pawns)
        {
            if (cache.Count == 0)
                filledAt = Time.realtimeSinceStartup;
            cache[mapPawns] = new List<Pawn>(pawns);
        }
    }

    [HarmonyPatchCategory(Features.ContainerCache)]
    [HarmonyPatch(typeof(PawnGenerator), nameof(PawnGenerator.GeneratePawn), typeof(PawnGenerationRequest))]
    public static class Patch_PawnGenerator_GeneratePawn_Scope
    {
        public static void Prefix() => UnspawnedCache.Enter();

        public static Exception Finalizer(Exception __exception)
        {
            UnspawnedCache.Exit();
            return __exception;
        }
    }

    /// <summary>
    /// Keeps the cache across all pawns of one group (raid, caravan, quest group), not just within one pawn. In
    /// development mode, slow groups that were generated immediately (not deferred) are logged.
    /// </summary>
    [HarmonyPatchCategory(Features.ContainerCache)]
    [HarmonyPatch(typeof(PawnGroupKindWorker), nameof(PawnGroupKindWorker.GeneratePawns),
        typeof(PawnGroupMakerParms), typeof(PawnGroupMaker), typeof(bool))]
    public static class Patch_PawnGroupKindWorker_GeneratePawns_Scope
    {
        private const double LogThresholdMs = 100;

        public static void Prefix(out long __state)
        {
            __state = Stopwatch.GetTimestamp();
            UnspawnedCache.Enter();
        }

        public static Exception Finalizer(Exception __exception, PawnGroupMakerParms parms, List<Pawn> __result, long __state)
        {
            UnspawnedCache.Exit();
            if (Features.LogDiagnostics && !DeferredRaids.AnyReplaying)
            {
                double ms = (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
                if (ms >= LogThresholdMs)
                    Log.Message($"[DeferredRaidGeneration] Generated {__result?.Count ?? 0} pawns ({parms?.groupKind?.defName}, not deferred) in {ms:F0} ms.");
            }
            return __exception;
        }
    }

    [HarmonyPatchCategory(Features.ContainerCache)]
    [HarmonyPatch(typeof(MapPawns), nameof(MapPawns.AllPawnsUnspawned), MethodType.Getter)]
    public static class Patch_MapPawns_AllPawnsUnspawned
    {
        private static readonly AccessTools.FieldRef<MapPawns, List<Pawn>> resultBuffer =
            AccessTools.FieldRefAccess<MapPawns, List<Pawn>>("allPawnsUnspawnedResult");

        // Development-mode statistics, reported with each deferred group.
        public static int Hits, Misses, Items, OutsideMisses;
        public static double HitMs, MissMs, OutsideMs;

        public static bool Prefix(MapPawns __instance, ref List<Pawn> __result, out long __state)
        {
            __state = Features.LogDiagnostics ? Stopwatch.GetTimestamp() : 0;
            if (!UnspawnedCache.Active || !UnspawnedCache.TryGet(__instance, out List<Pawn> cached))
                return true;
            List<Pawn> buffer = resultBuffer(__instance);
            buffer.Clear();
            buffer.AddRange(cached);
            __result = buffer;
            if (__state != 0)
            {
                Hits++;
                Items += cached.Count;
                HitMs += (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
            }
            return false;
        }

        public static void Postfix(MapPawns __instance, List<Pawn> __result, bool __runOriginal, long __state)
        {
            if (!__runOriginal)
                return;
            if (UnspawnedCache.Active && __result != null)
                UnspawnedCache.Store(__instance, __result);
            if (__state == 0)
                return;
            double ms = (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
            if (!UnspawnedCache.Active)
            {
                OutsideMisses++;
                OutsideMs += ms;
                return;
            }
            Misses++;
            Items += __result?.Count ?? 0;
            MissMs += ms;
        }

        public static string Report()
        {
            int calls = Hits + Misses;
            string text = $"container walk during generation: {Misses} misses ({MissMs:F0} ms), {Hits} hits ({HitMs:F0} ms), {(calls == 0 ? 0 : Items / calls)} pawns per list; "
                + $"outside generation: {OutsideMisses} walks ({OutsideMs:F0} ms)";
            ResetStats();
            return text;
        }

        public static void ResetStats()
        {
            Hits = Misses = Items = OutsideMisses = 0;
            HitMs = MissMs = OutsideMs = 0;
        }
    }

    /// <summary>
    /// Pawn.SpawnSetup calls RemoveDiedThoughts, which lists every living pawn in the world (including a walk of every
    /// container on every map) and scans their memories for "this pawn died" thoughts. For a replayed group the
    /// memories that mention any of its pawns are found once; each pawn then only checks those holders. The removal
    /// itself is vanilla.
    /// </summary>
    [HarmonyPatchCategory(Features.ArrivalSmoothing)]
    [HarmonyPatch(typeof(PawnDiedOrDownedThoughtsUtility), nameof(PawnDiedOrDownedThoughtsUtility.RemoveDiedThoughts))]
    public static class Patch_PawnDiedOrDownedThoughtsUtility_RemoveDiedThoughts
    {
        public static bool Prefix(Pawn pawn)
        {
            HashSet<Pawn> group = DeferredRaids.ReplayPawns;
            if (group == null || !group.Contains(pawn))
                return true;
            if (DeferredRaids.DiedThoughtHolders == null)
            {
                var holders = new List<Pawn>();
                foreach (Pawn p in PawnsFinder.AllMapsWorldAndTemporary_Alive)
                {
                    List<Thought_Memory> memories = p.needs?.mood?.thoughts?.memories?.Memories;
                    if (memories != null && memories.Any(m => m.otherPawn != null && group.Contains(m.otherPawn)))
                        holders.Add(p);
                }
                DeferredRaids.DiedThoughtHolders = holders;
            }
            foreach (Pawn item in DeferredRaids.DiedThoughtHolders)
            {
                if (item == pawn || item.needs?.mood == null)
                    continue;
                MemoryThoughtHandler memories = item.needs.mood.thoughts.memories;
                memories.RemoveMemoriesOfDefWhereOtherPawnIs(ThoughtDefOf.KnowColonistDied, pawn);
                memories.RemoveMemoriesOfDefWhereOtherPawnIs(ThoughtDefOf.KnowPrisonerDiedInnocent, pawn);
                memories.RemoveMemoriesOfDefWhereOtherPawnIs(ThoughtDefOf.PawnWithGoodOpinionDied, pawn);
                memories.RemoveMemoriesOfDefWhereOtherPawnIs(ThoughtDefOf.PawnWithBadOpinionDied, pawn);
                if (ModsConfig.BiotechActive)
                    memories.RemoveMemoriesOfDefWhereOtherPawnIs(ThoughtDefOf.Stillbirth, pawn);
                List<PawnRelationDef> relations = DefDatabase<PawnRelationDef>.AllDefsListForReading;
                for (int i = 0; i < relations.Count; i++)
                {
                    ThoughtDef died = relations[i].GetGenderSpecificDiedThought(pawn);
                    if (died != null)
                        memories.RemoveMemoriesOfDefWhereOtherPawnIs(died, pawn);
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Assaulting raiders decide whether to start stealing by having every raider look for the most valuable item
    /// within 7 cells (Trigger_HighValueThingsAround, every 120 ticks); once stealing, the lord repeats that search for
    /// every raider still fighting (LordToil_StealCover, every 181 ticks and whenever duties are updated). Each search
    /// computes the market value of every haulable thing it passes before checking whether it can be stolen, so raiders
    /// standing close together compute the same items (including corpses, worth the whole pawn) over and over. Inside
    /// one such loop over the lord's pawns each item's value is computed once and reused; nothing in the loop changes
    /// item values. Same idea as Raider Approach Lag Fix by OldManYoung, extended to the stealing phase.
    /// </summary>
    public static class StealValueCache
    {
        private const int ReportIntervalTicks = 600;

        private static int depth;
        private static readonly Dictionary<Thing, float> cache = new Dictionary<Thing, float>();

        /// <summary>Debug switch for A/B tests against vanilla behaviour; loops are still timed. Not saved.</summary>
        public static bool Disabled;

        // Development-mode statistics, logged about every ReportIntervalTicks while loops run.
        private static long loopStart;
        private static int loops;
        private static double loopMsTotal;
        private static double loopMsMax;
        private static int lookups;
        private static int computed;
        private static int windowStartTick = -1;

        public static bool Active => depth > 0 && !Disabled;

        [DebugAction("Deferred Raid Generation", "Toggle steal value cache (A/B test)", allowedGameStates = AllowedGameStates.Playing)]
        private static void ToggleCache()
        {
            Disabled = !Disabled;
            Messages.Message(Disabled ? "Steal value cache: OFF (vanilla)." : "Steal value cache: ON.",
                MessageTypeDefOf.NeutralEvent, false);
        }

        /// <summary>
        /// Sends every assaulting lord on the current map into its stealing toil, as Trigger_HighValueThingsAround would.
        /// Raiders without anything worth stealing nearby keep assaulting, and that toil keeps searching for them.
        /// </summary>
        [DebugAction("Deferred Raid Generation", "Raiders start stealing (test)", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        private static void StartStealing()
        {
            int count = 0;
            foreach (Lord lord in Find.CurrentMap.lordManager.lords.ToList())
            {
                if (lord.CurLordToil is LordToil_StealCover)
                    continue;
                LordToil steal = lord.Graph.lordToils.FirstOrDefault(t => t is LordToil_StealCover cover && cover.cover);
                if (steal == null)
                    continue;
                lord.GotoToil(steal);
                count++;
            }
            Messages.Message($"Raiders start stealing: {count} lord(s).", MessageTypeDefOf.NeutralEvent, false);
        }

        public static void Enter()
        {
            if (depth++ == 0 && Features.LogDiagnostics)
                loopStart = Stopwatch.GetTimestamp();
        }

        public static void Exit()
        {
            if (depth > 0)
                depth--;
            if (depth > 0)
                return;
            cache.Clear();
            if (Features.LogDiagnostics && loopStart != 0)
            {
                double ms = (Stopwatch.GetTimestamp() - loopStart) * 1000.0 / Stopwatch.Frequency;
                loopStart = 0;
                loops++;
                loopMsTotal += ms;
                loopMsMax = Math.Max(loopMsMax, ms);
                Report();
            }
        }

        public static void Clear()
        {
            depth = 0;
            cache.Clear();
            loopStart = 0;
            ResetStats();
            windowStartTick = -1;
        }

        public static bool TryGet(Thing thing, out float value)
        {
            if (Features.LogDiagnostics)
                lookups++;
            return cache.TryGetValue(thing, out value);
        }

        public static void Store(Thing thing, float value)
        {
            if (Features.LogDiagnostics)
                computed++;
            cache[thing] = value;
        }

        private static void Report()
        {
            int tick = Find.TickManager?.TicksGame ?? 0;
            if (windowStartTick < 0 || tick < windowStartTick)
                windowStartTick = tick;
            if (tick - windowStartTick < ReportIntervalTicks)
                return;
            string reuse = Disabled ? "cache off" : $"{lookups} item values looked up, {computed} computed";
            Log.Message($"[DeferredRaidGeneration] Steal searches in the last {tick - windowStartTick} ticks: {loops} loops, "
                + $"avg {loopMsTotal / loops:F2} ms, max {loopMsMax:F2} ms; {reuse}.");
            ResetStats();
            windowStartTick = tick;
        }

        private static void ResetStats()
        {
            loops = 0;
            loopMsTotal = 0;
            loopMsMax = 0;
            lookups = 0;
            computed = 0;
        }
    }

    [HarmonyPatchCategory(Features.StealCache)]
    [HarmonyPatch(typeof(StealAIUtility), nameof(StealAIUtility.TotalMarketValueAround))]
    public static class Patch_StealAIUtility_TotalMarketValueAround_Scope
    {
        public static void Prefix() => StealValueCache.Enter();

        public static Exception Finalizer(Exception __exception)
        {
            StealValueCache.Exit();
            return __exception;
        }
    }

    /// <summary>The periodic search for raiders still fighting; same condition as the vanilla loop.</summary>
    [HarmonyPatchCategory(Features.StealCache)]
    [HarmonyPatch(typeof(LordToil_DoOpportunisticTaskOrCover), nameof(LordToil_DoOpportunisticTaskOrCover.LordToilTick))]
    public static class Patch_LordToil_DoOpportunisticTaskOrCover_LordToilTick_Scope
    {
        public static void Prefix(LordToil_DoOpportunisticTaskOrCover __instance, out bool __state)
        {
            __state = __instance is LordToil_StealCover && __instance.cover && Find.TickManager.TicksGame % 181 == 0;
            if (__state)
                StealValueCache.Enter();
        }

        public static Exception Finalizer(Exception __exception, bool __state)
        {
            if (__state)
                StealValueCache.Exit();
            return __exception;
        }
    }

    [HarmonyPatchCategory(Features.StealCache)]
    [HarmonyPatch(typeof(LordToil_DoOpportunisticTaskOrCover), nameof(LordToil_DoOpportunisticTaskOrCover.UpdateAllDuties))]
    public static class Patch_LordToil_DoOpportunisticTaskOrCover_UpdateAllDuties_Scope
    {
        public static void Prefix(LordToil_DoOpportunisticTaskOrCover __instance, out bool __state)
        {
            __state = __instance is LordToil_StealCover;
            if (__state)
                StealValueCache.Enter();
        }

        public static Exception Finalizer(Exception __exception, bool __state)
        {
            if (__state)
                StealValueCache.Exit();
            return __exception;
        }
    }

    [HarmonyPatchCategory(Features.StealCache)]
    [HarmonyPatch(typeof(StealAIUtility), nameof(StealAIUtility.GetValue))]
    public static class Patch_StealAIUtility_GetValue
    {
        public static bool Prefix(Thing thing, ref float __result)
        {
            return !(StealValueCache.Active && thing != null && StealValueCache.TryGet(thing, out __result));
        }

        public static void Postfix(Thing thing, float __result, bool __runOriginal)
        {
            if (__runOriginal && StealValueCache.Active && thing != null)
                StealValueCache.Store(thing, __result);
        }
    }

    /// <summary>
    /// Dynamic Diplomacy's full-simulation conquest generates an arena map and spawns both armies in one frame
    /// (IncidentWorker_NPCConquest.InitArenaMap). The armies' pawns are generated ahead of time; the map is still
    /// generated when the arena starts. Applied only when Dynamic Diplomacy is loaded.
    /// </summary>
    public static class DynamicDiplomacyPatch
    {
        private static MethodInfo initArenaMap;

        public static void TryPatch(Harmony harmony)
        {
            Type conquest = AccessTools.TypeByName("DynamicDiplomacy.IncidentWorker_NPCConquest");
            initArenaMap = conquest == null ? null : AccessTools.Method(conquest, "InitArenaMap");
            MethodInfo generatePawn = AccessTools.Method(typeof(PawnGenerator), nameof(PawnGenerator.GeneratePawn),
                new[] { typeof(PawnKindDef), typeof(Faction), typeof(PlanetTile?) });
            if (initArenaMap == null || generatePawn == null)
                return;
            // The arena prefix goes last: unpatching the category cannot remove these manual patches, and the
            // GeneratePawn prefix does nothing without a deferred arena, so a failure here leaves DD untouched.
            harmony.Patch(generatePawn, prefix: new HarmonyMethod(typeof(DynamicDiplomacyPatch), nameof(GeneratePawnPrefix)));
            harmony.Patch(initArenaMap, prefix: new HarmonyMethod(typeof(DynamicDiplomacyPatch), nameof(InitArenaMapPrefix)));
        }

        public static bool InitArenaMapPrefix(object[] __args, Faction baseAttacker, Faction baseDefender,
            List<PawnKindDef> lhs, List<PawnKindDef> rhs, bool silenced, Map existingMap)
        {
            DeferredRaids component = DeferredRaids.Instance;
            // The silenced calls re-create an arena for a player caravan arriving at it; leave those alone.
            if (component == null || DeferredRaids.Disabled || DeferredRaids.AnyReplaying || silenced || existingMap != null || lhs == null || rhs == null
                || lhs.Count + rhs.Count < DeferredRaids.MinPawnsToDefer)
                return true;
            var kinds = new List<KeyValuePair<PawnKindDef, Faction>>();
            kinds.AddRange(lhs.Select(k => new KeyValuePair<PawnKindDef, Faction>(k, baseAttacker)));
            kinds.AddRange(rhs.Select(k => new KeyValuePair<PawnKindDef, Faction>(k, baseDefender)));
            component.Enqueue(new PendingArena { InitArenaMap = initArenaMap, Args = (object[])__args.Clone(), Kinds = kinds });
            if (Features.LogDiagnostics)
                Log.Message($"[DeferredRaidGeneration] Deferred NPC conquest arena: {kinds.Count} pawns, {baseAttacker} vs {baseDefender}.");
            return false;
        }

        /// <summary>During an arena replay, DD's per-kind GeneratePawn calls take the matching pre-generated pawn.</summary>
        public static bool GeneratePawnPrefix(PawnKindDef kindDef, Faction faction, ref Pawn __result)
        {
            PendingArena arena = DeferredRaids.ReplayingArena;
            if (arena == null)
                return true;
            int index = arena.Generated.FindIndex(p => p.kindDef == kindDef && p.Faction == faction);
            if (index < 0)
                return true;
            __result = arena.Generated[index];
            arena.Generated.RemoveAt(index);
            return false;
        }
    }

    /// <summary>
    /// An autosave while groups are still being generated would have to finish them first, which brings back the
    /// freeze at an unpredictable moment. While something is pending, the autosave counter is held one tick short of
    /// firing, so the autosave happens on the first tick after generation finishes. A hold longer than
    /// MaxHoldSeconds of real time lets the autosave through (it then finishes the groups as a manual save does).
    /// </summary>
    [HarmonyPatchCategory(Features.AutosaveHold)]
    [HarmonyPatch(typeof(Autosaver), nameof(Autosaver.AutosaverTick))]
    public static class Patch_Autosaver_AutosaverTick
    {
        // A minute, or twice the longest preparation time so a group that comes due late is not cut short.
        private static float MaxHoldSeconds => Math.Max(60f, DeferredRaidGenerationMod.Settings.MaxSeconds * 2f);
        private static readonly AccessTools.FieldRef<Autosaver, int> ticksSinceSave =
            AccessTools.FieldRefAccess<Autosaver, int>("ticksSinceSave");
        private static readonly MethodInfo intervalGetter = AccessTools.PropertyGetter(typeof(Autosaver), "AutosaveIntervalTicks");
        private static float holdStart = -1f;

        [DebugAction("Deferred Raid Generation", "Autosave in ~5 s (test)", allowedGameStates = AllowedGameStates.Playing)]
        private static void AutosaveSoon()
        {
            Autosaver autosaver = Find.Autosaver;
            ticksSinceSave(autosaver) = Math.Max(0, (int)intervalGetter.Invoke(autosaver, null) - 300);
            Messages.Message("Autosave will trigger in 300 ticks.", MessageTypeDefOf.NeutralEvent, false);
        }

        public static bool Prefix(Autosaver __instance)
        {
            if (DeferredRaids.Instance?.HasPending != true)
            {
                if (holdStart >= 0f && Features.LogDiagnostics)
                    Log.Message($"[DeferredRaidGeneration] Autosave released after waiting {Time.realtimeSinceStartup - holdStart:F1} s for pending groups.");
                holdStart = -1f;
                return true;
            }
            int interval = (int)intervalGetter.Invoke(__instance, null);
            if (ticksSinceSave(__instance) + 1 < interval)
                return true;
            if (holdStart < 0f)
            {
                holdStart = Time.realtimeSinceStartup;
                if (Features.LogDiagnostics)
                    Log.Message("[DeferredRaidGeneration] Autosave held until pending groups finish generating.");
            }
            if (Time.realtimeSinceStartup - holdStart > MaxHoldSeconds)
            {
                holdStart = -1f;
                return true;
            }
            ticksSinceSave(__instance) = interval - 1;
            return false;
        }
    }

    [HarmonyPatch(typeof(GameDataSaveLoader), nameof(GameDataSaveLoader.SaveGame))]
    public static class Patch_GameDataSaveLoader_SaveGame
    {
        public static void Prefix()
        {
            try
            {
                StaggeredArrivals.FlushAll();
                DeferredRaids.Instance?.FlushAll();
            }
            catch (Exception e)
            {
                Log.Error("[DeferredRaidGeneration] Could not finish pending raids before saving: " + e);
            }
        }
    }
}
