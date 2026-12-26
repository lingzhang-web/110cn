using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Serve100.Game;

public enum LocalDungeonPhase { Idle, Selecting, Loading, Ready }
public sealed record LocalDungeonMonster(uint Code, byte Level, byte Type,bool BlocksRoom=true)
{
    // A hostile map APC shares the run's combat owner, while its native spawn
    // uses the AIC script row and category5/8 rather than the monster catalog.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public byte? AiScriptIndex {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public uint? NativeSpawnIndex {get;init;}
    // Zero-based index in the map's [special passive object] list.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public byte? SpecialPassiveObjectIndex {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool Dummy {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public ushort HellPhase {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool ClassicHellApc {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool WatcherIntruder {get;init;}
}
public sealed record LocalDungeonCompanion(uint Code,byte Level,byte Type,byte ScriptIndex)
{
    public bool CreditsPlayerKills {get;init;}
}
public sealed record LocalDungeonRoom(byte X, byte Y, uint MapId, ImmutableArray<LocalDungeonMonster> Monsters, byte Gates=15)
{
    public LocalDungeonScriptTransfer? ScriptTransfer {get;init;}
    public LocalStormLaneCleanupRule? StormCleanup {get;init;}
    public LocalStormLaneArrivalRule? StormArrival {get;init;}
    public ImmutableArray<LocalDungeonCinematicDestroyRule> CinematicDestroys {get;init;}=[];
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public LocalDungeonCinematicClearProof? CinematicClear {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public LocalDungeonCinematicClearProof? CinematicEntry {get;init;}
    // A separately cached, noncombat cinematic scene at the same grid cell.
    public LocalDungeonRoom? CinematicLayer { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public LocalDungeonRoom? CinematicInterlude { get; init; }
    public ImmutableArray<LocalDungeonRoom> ExtraCinematicLayers { get; init; }=[];
    public ImmutableHashSet<uint> MapAliases { get; init; }=ImmutableHashSet<uint>.Empty;
    public ImmutableArray<uint> PassiveObjectCodes { get; init; }=[];
    // 遗忘之地宝箱：同一模板在本房只登记一次，打开时按这些表序号各抽一次。
    public ImmutableArray<LocalLostLandObjectDrop> LostLandObjectDrops { get; init; }=[];
    public ImmutableHashSet<uint> NpcTemplates { get; init; }=ImmutableHashSet<uint>.Empty;
    public ImmutableArray<LocalDungeonCompanion> Companions { get; init; }=[];
}
public sealed record LocalDungeonDefinition(uint Id, byte MinimumLevel, byte MazeIndex, byte BossX, byte BossY, LocalDungeonRoom Start)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool MistAnomalyActive { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public LocalEvildomChallengeResource? EvildomChallenge {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public LocalOperationHopeQuota? OperationHopeQuota {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public LocalEvildomClearCondition? EvildomClearCondition {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public LocalEvildomClearCondition? RaidClearCondition {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public LocalDungeonStoryExperience? StoryExperience {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableArray<uint>? NamedMonsterCodes {get;init;}
    // PVF dungeon basis, separate from admission, player and generated monster
    // levels. Zero retains compatibility for definitions without this source.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public byte BasisLevel { get; init; }
    public ImmutableArray<LocalDungeonRoom> Rooms { get; init; }=[];
    public decimal ExperienceMultiplier { get; init; }=1;
    public string ResourceHash { get; init; }="";
    public ImmutableHashSet<ushort> QuestConnections { get; init; }=ImmutableHashSet<ushort>.Empty;
    public byte Difficulty { get; init; }
    public bool DisableDrops { get; init; }
    public bool DisableClearReward { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool DisableBlackDiamondCardReward { get; init; }
    public bool DisableExperience { get; init; }
    // Native resource selectors for the secondary PVF drop grammars.  These
    // flags are frozen from the dungeon text; they are not inferred from the
    // requested difficulty or from a server-owned dungeon id list.
    public bool HellDungeon { get; init; }
    public bool TowerOfGrief { get; init; }
    public uint ResourceVariant {get;init;}
    public uint EntryTicketCount {get;init;}
    public LocalWisdomReward? WisdomReward {get;init;}
    public ImmutableArray<LocalWisdomPass> WisdomPasses {get;init;}=[];
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<LocalWisdomMaterial> WisdomMaterials {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<uint> ExtraWisdomMaterialIds {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public LocalWatcherResources? Watcher {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public LocalWatcherReward? WatcherReward {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public LocalMaterialEntryCost? MaterialEntryCost {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public LocalHarlemHellConfig? HarlemHell {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public byte? HellRoomX {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public byte? HellRoomY {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public byte HellRoomType {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public byte ActiveHarlemHellMode {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public LocalClassicHellPlan? ClassicHell {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool ClassicHellActive {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool NativeInferno {get;init;}
    [JsonIgnore]
    public LocalMaterialEntryCost? RunEntryCost=>ClassicHellActive?ClassicHell?.Cost:MaterialEntryCost;
    // Local reward-owner scope for completion, card and quest reward pools,
    // independent of the PVF monster ground-drop qualification below.
    public bool UsesOrdinaryRewards { get; init; }=true;
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsTrainingRoom { get; init; }
    // Monster ground drops have a separate PVF qualification.  A dungeon can
    // retain its native monster drops while its clear/card rewards remain
    // disabled (for example a designated-difficulty quest maze).
    public bool UsesOrdinaryMonsterDrops { get; init; }=true;
    public bool AllowsOrdinaryMonsterDrops
        =>!DisableDrops&&UsesOrdinaryMonsterDrops&&(UsesOrdinaryRewards||Difficulty!=0);
    public ushort EntryFatigueCost { get; init; }=1;
    public ushort RoomFatigueCost { get; init; }=1;
    public ImmutableArray<byte> SelectableDifficulties { get; init; }=[];
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<uint?> Client110FameByDifficulty { get; init; }
    // PVF's [difficulty dropitem list] is a five-slot table.  Empty slots are
    // retained so the selected native difficulty can be checked without
    // inferring a row from its position in a shortened guide table.
    public ImmutableArray<ImmutableArray<uint>> DifficultyDropItems { get; init; }=[];
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasClient110DropGroups { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<ImmutableArray<int>> DifficultyDropGroupIds { get; init; }
    public ImmutableArray<ushort> ChallengeStages {get;init;}=[];
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public ushort ChallengeStage {get;init;}
    public LocalTournamentDefinition? Tournament {get;init;}
    public LocalRubyFloor? RubyFloor {get;init;}
    public LocalRubyResources? RubyResources {get;init;}
    public bool Abaddon {get;init;}
    public byte MaximumPartyMembers {get;init;}=4;
    public LocalAbaddonFixedReward? AbaddonReward {get;init;}
    public LocalAbaddonMechanics? AbaddonMechanics {get;init;}
    public ImmutableArray<LocalAbaddonMailReward> AbaddonMailRewards {get;init;}=[];
    public ImmutableArray<LocalDungeonWarp> Warps {get;init;}=[];
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public LocalSuddenDungeonMissionConfig? SuddenMissionConfig {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public LocalSuddenDungeonMissionActive? SuddenMission {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool AllowMoveWithLivingMonsters {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool IndividualMapMovement {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool Client110RelaxedStory {get;init;}
    // 4000 retains its previous box policy; general native map materials
    // use the same resource shape, but a separate reserved ground identity.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool NativeSpecialObjectMaterials {get;init;}
    public ImmutableArray<LocalLostLandItemTable> LostLandItemTables {get;init;}=[];
    public string LostLandDropHash {get;init;}="";
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public LocalOperationHopeLayout? OperationHope {get;init;}
    // Ordinary fallback mazes (no accepted quest branch) may be entered at any
    // difficulty enabled by the native [difficulty level] flags. Quest-designated
    // mazes keep their frozen difficulty; the story-mode exp table only covers
    // its declared slots, so it is cleared for the free difficulty selection.
    public LocalDungeonDefinition? SelectDifficulty(byte difficulty)=>Difficulty==difficulty?this
        :QuestConnections.IsEmpty&&SelectableDifficulties.Contains(difficulty)
            ?this with {Difficulty=difficulty,StoryExperience=null}:null;
    // 剧情/任务固定难度迷宫（如安徒恩心脏 233 剧情迷宫，PVF 固定难度2）在客户端没有
    // 难度选择，原生入场包发送 difficulty=0；仅当 quest hint 命中该固定迷宫声明的
    // 任务连接时按定义难度进入，其余请求仍按原规则拒绝。
    public LocalDungeonDefinition? SelectEnterDifficulty(uint hint,byte difficulty)
        =>SelectDifficulty(difficulty) is {} selected?selected
            :(Id==7123||Tournament is not null)&&!SelectableDifficulties.IsEmpty&&SelectableDifficulties.Contains(difficulty)
                ?this with {Difficulty=difficulty}
            // 110CN 剧情冒险重做后，带 [quest connection] 且 PVF 声明了 [difficulty level] 的剧情图
            // 允许在 SelectableDifficulties 范围内切换难度（如 巡礼者的安息处 100000006 等）。
            // 若 StoryExperience 覆盖该难度则保留，否则置空避免结算阶段越界。
            :Client110RelaxedStory&&!QuestConnections.IsEmpty&&SelectableDifficulties.Contains(difficulty)
                ?this with
                {
                    Difficulty=difficulty,
                    StoryExperience=StoryExperience is {} story&&!story.BonusPercents.IsDefault&&difficulty<story.BonusPercents.Length
                        ?story:null
                }
            :difficulty==0&&!QuestConnections.IsEmpty&&SelectableDifficulties.IsEmpty
                &&hint is >0 and <=ushort.MaxValue&&QuestConnections.Contains((ushort)hint)
                ?this:null;
    // Story-mode [difficulty size] tables only declare the slots they cover.
    // A freely selected native difficulty beyond those slots has no story
    // bonus, so the runtime definition drops the profile instead of indexing
    // a missing rate. Prepared catalog rows keep the original table.
    public LocalDungeonDefinition ScopeStoryExperience()
        =>StoryExperience is {} profile
            &&(profile.BonusPercents.IsDefault||Difficulty>=profile.BonusPercents.Length)
                ?this with {StoryExperience=null}:this;
    public bool MatchesPreparedVariant(LocalDungeonDefinition candidate)=>candidate==this
        ||candidate is {ClassicHellActive:true,ClassicHell:{} hell}&&ClassicHell is null
            &&Rooms.FirstOrDefault(r=>r.X==hell.X&&r.Y==hell.Y) is {} original
            &&MatchesPreparedVariant(candidate with {ClassicHell=null,ClassicHellActive=false,
                Start=candidate.Start.X==hell.X&&candidate.Start.Y==hell.Y?original:candidate.Start,
                Rooms=Rooms})&&LocalClassicHellRules.RoomsMatch(Rooms,candidate.Rooms,hell)
        ||OperationHope is {} hope&&Rooms.Any(room=>room.X==candidate.BossX&&room.Y==candidate.BossY&&hope.IsTerminal(room))
            &&(candidate with {BossX=BossX,BossY=BossY})==this
        ||LocalGuildDungeonRules.MatchesPrepared(this,candidate)
        ||Watcher is not null&&LocalWatcherRules.MatchesPrepared(this,candidate)
        ||HarlemHell is not null&&LocalHarlemHellRules.MatchesPrepared(this,candidate)
        ||SelectableDifficulties.Contains(candidate.Difficulty)
            &&(ChallengeStages.IsEmpty?candidate.ChallengeStage==ChallengeStage:ChallengeStages.Contains(candidate.ChallengeStage))
            &&candidate.StoryExperience==(this with {Difficulty=candidate.Difficulty}).ScopeStoryExperience().StoryExperience
            &&(candidate with {Difficulty=Difficulty,ChallengeStage=ChallengeStage,StoryExperience=StoryExperience,
                WisdomReward=Id==LocalWisdomRules.Dungeon?WisdomReward:candidate.WisdomReward})==this;
}
public sealed record LocalDungeonStoryExperience(ImmutableArray<uint> BonusPercents)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<uint> NamedPercents {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<uint> BossPercents {get;init;}
}
public interface ILocalDungeonCatalog
{
    LocalRubyResources? RubyResources=>null;
    // Diagnostic metadata only; never grants selector or entry permission.
    byte? MinimumEntryLevel(int gate,uint id,LocalCharacter character)=>null;
    ImmutableArray<uint> Available(int gate, byte level);
    ImmutableArray<uint> AvailableForCharacter(int gate,LocalCharacter character)=>Available(gate,character.Level);
    LocalDungeonDefinition? Get(int gate, uint id, byte level);
    LocalDungeonDefinition? GetForCharacter(int gate,uint id,LocalCharacter character,uint questHint,ImmutableArray<ushort> eligibleQuests)
        =>Get(gate,id,character.Level);
    LocalDungeonDefinition? GetForCharacter(int gate,uint id,LocalCharacter character,uint questHint,ImmutableArray<ushort> eligibleQuests,byte difficulty)
        =>GetForCharacter(gate,id,character,questHint,eligibleQuests);
    LocalDungeonDefinition? GetForCharacter(int gate,uint id,LocalCharacter character,uint questHint,ImmutableArray<ushort> eligibleQuests,byte difficulty,uint seed)
        =>GetForCharacter(gate,id,character,questHint,eligibleQuests,difficulty);
    LocalDungeonDefinition? GetForCharacter(int gate,uint id,LocalCharacter character,uint questHint,ImmutableArray<ushort> eligibleQuests,byte difficulty,uint seed,ushort challengeStage)
        =>challengeStage==0?GetForCharacter(gate,id,character,questHint,eligibleQuests,difficulty,seed):null;
    LocalClassicHellPlan? PrepareClassicHell(int gate,LocalDungeonDefinition definition,uint seed)=>null;
    LocalDungeonDefinition? GetForCharacter(int gate,uint id,LocalCharacter character,uint questHint,ImmutableArray<ushort> eligibleQuests,byte difficulty,uint seed,ushort challengeStage,bool mistAnomalyActive)
        =>GetForCharacter(gate,id,character,questHint,eligibleQuests,difficulty,seed,challengeStage);
    LocalDungeonDefinition? GetPartyWisdomForCharacter(int gate,LocalCharacter character,byte difficulty,uint seed)=>null;
    LocalDungeonDefinition? GetWisdomForCharacter(int gate,LocalCharacter character,byte difficulty,uint seed,bool potionBoost)
        =>potionBoost?null:GetForCharacter(gate,LocalWisdomRules.Dungeon,character,0,[],difficulty,seed);
    bool IsQuestDestination(int gate,uint dungeon,LocalQuestDefinition quest)=>quest.DestinationDungeons.Contains(checked((int)dungeon));
}
/// <summary>Connection-owned network identities. Roster/town/run resets deliberately
/// do not replace this module state; a new GameSession begins a new key space.</summary>
public sealed record LocalDungeonActorSpace(Guid Owner,int NextActor=402) : IModuleState
{
    public (ushort First,LocalDungeonActorSpace Next) Reserve(Guid owner,LocalDungeonDefinition definition,int? dynamicCount=null,int alignModulus=1,int alignRemainder=0)
    {
        if(Owner!=owner || NextActor is <402 or >ushort.MaxValue)
            throw new InvalidDataException("Dungeon actor allocator does not belong to this connection");
        if(alignModulus<1)
            throw new InvalidDataException("Actor alignment modulus must be positive");
        var layout=LocalDungeonNavigation.LayoutFor(definition);
        int count=dynamicCount??Math.Max(1,layout.ActorCount);
        if(count<1)throw new InvalidDataException("Actor reservation must be positive");
        int first=AlignActorFirst(NextActor,alignModulus,alignRemainder);
        // Native passive deaths use their template code in the same notice key
        // space as generated actors. Keep the entire run's contiguous allocation
        // clear of those keys, including later rooms and companions.
        foreach(uint code in LocalDungeonNavigation.Scenes(layout.Rooms).SelectMany(r=>r.PassiveObjectCodes).Distinct().Order())
        {
            if(code<(uint)first)continue;
            if(code>=(long)first+count)break;
            first=AlignActorFirst(checked((int)code+1),alignModulus,alignRemainder);
        }
        if((long)first+count>ushort.MaxValue)
            throw new InvalidDataException("This connection has exhausted its dungeon actor identities");
        return(checked((ushort)first),this with {NextActor=checked(first+count)});
    }
    private static int AlignActorFirst(int value,int modulus,int remainder)
    {
        if(modulus<=1)return value;
        int target=((remainder%modulus)+modulus)%modulus;
        int current=value%modulus;
        int delta=(target-current+modulus)%modulus;
        return checked(value+delta);
    }
}
public sealed record LocalDungeonState(Guid Owner, long Epoch, ushort CharacterId, LocalDungeonPhase Phase,
    int Gate, ImmutableArray<uint> Permissions, LocalDungeonDefinition? Definition=null, uint Seed=0) : IModuleState
{
    public static LocalDungeonState Empty { get; } = new(Guid.Empty,0,0,LocalDungeonPhase.Idle,-1,[]);
    // Freeze the operation projected in N2468 for this run, before the party selects its next card.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public short DuskyOperation { get; init; }
    // Keep legacy wire/storage property names. One committed world is shared by every
    // member view. Changing a fact while planning forks only that immutable value.
    internal LocalDungeonProgress Progress { get; init; } = LocalDungeonProgress.Empty;
    public Guid RunId
    {
        get => Progress.RunId;
        init { if (value != Progress.RunId) Progress = Progress with { RunId = value }; }
    }
    [JsonIgnore] public LocalDungeonDamage? Damage { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public Guid ReceiptOwner {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public long ReceiptEpoch {get;init;}
    [JsonIgnore] public Guid FactOwner=>ReceiptOwner==Guid.Empty?Owner:ReceiptOwner;
    [JsonIgnore] public long FactEpoch=>ReceiptOwner==Guid.Empty?Epoch:ReceiptEpoch;
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public Guid SharedPartyGeneration {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public LocalGuildPartyDungeonIdentity? GuildParty {get;init;}
    [JsonPropertyName("OperationHopePartyMembers")]
    public ImmutableArray<ushort> PartyCombatMembers {get;init;}=[];
    [JsonPropertyName("OperationHopePartySlots")]
    public ImmutableArray<byte> PartyCombatSlots {get;init;}=[];
    public uint RequestedDungeon {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequestedClassicHell {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public byte? NextTaskPreferredDifficulty {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public uint NextTaskTargetDungeon {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public byte? NextTaskOriginalDifficulty {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public long StormWrathWeek {get;init;}
    public LocalDungeonSummonState? NativeSummon { get; init; }
    internal LocalDungeonMerchantSummon? MerchantSummon { get; init; }
    public ImmutableArray<LocalGmApcSpawn> GmApcs {get;init;}=[];
    public ushort ActorFirst { get; init; }=402;
    public byte RewardLevel { get; init; }
    // Native monster-drop tables select the party column from the entry party
    // size. Ordinary local runs are single-player; Oculus carries its armed
    // party size into the same run state.
    public byte PartyMemberCount { get; init; }=1;
    public long StartedAtTimestamp { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public LocalVillageElevator? VillageElevator { get; init; }
    public ImmutableHashSet<ushort> DeadActors
    {
        get => Progress.DeadActors;
        init { if (!ReferenceEquals(value, Progress.DeadActors)) Progress = Progress with { DeadActors = value }; }
    }
    public ImmutableDictionary<ushort,LocalDungeonPendingCleanup> PendingBossCleanup {get;init;}=ImmutableDictionary<ushort,LocalDungeonPendingCleanup>.Empty;
    public ImmutableHashSet<(byte X,byte Y,uint Code)> DeadPassiveObjects { get; init; }=ImmutableHashSet<(byte,byte,uint)>.Empty;
    public ImmutableDictionary<uint,LocalDungeonGroundDrop> GroundDrops { get; init; }=ImmutableDictionary<uint,LocalDungeonGroundDrop>.Empty;
    public ImmutableHashSet<(byte X,byte Y)> LostLandBoxesPlanned { get; init; }=ImmutableHashSet<(byte,byte)>.Empty;
    public int NextGroundSlot { get; init; }=1;
    public ImmutableHashSet<(byte X,byte Y)> ClearedRooms
    {
        get => Progress.ClearedRooms;
        init { if (!ReferenceEquals(value, Progress.ClearedRooms)) Progress = Progress with { ClearedRooms = value }; }
    }
    public bool DungeonCleared
    {
        get => Progress.DungeonCleared;
        init { if (value != Progress.DungeonCleared) Progress = Progress with { DungeonCleared = value }; }
    }
    public LocalRubyEntry? RubyEntry {get;init;}
    public LocalAbaddonEntry? AbaddonEntry {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public LocalWeiyangRunEntry? WeiyangEntry {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public LocalEvildomWarRunProof? EvildomWarProof {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public LocalEvildomChallengeRunProof? EvildomChallengeProof {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public LocalExileRunIdentity? ExileEntry {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public LocalBlackPurgatoryRunIdentity? BlackPurgatoryEntry {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool Client110SpecialLobbyEntry {get;init;}
    [JsonIgnore]
    public ImmutableDictionary<ushort,LocalWeiyangAltarObservation> WeiyangAltarObservations {get;init;}
        =ImmutableDictionary<ushort,LocalWeiyangAltarObservation>.Empty;
    public LocalAbaddonRoomClock? AbaddonClock {get;init;}
    public byte AbaddonSymbols {get;init;}
    public long RubyViewWeek {get;init;}
    // One displayed snapshot per session, bounded by the native100-box list.
    public LocalRubyTreasury? RubyTreasureView {get;init;}
    public uint ClearElapsedMilliseconds { get; init; }
    public ImmutableArray<uint> MonsterExperienceTotals { get; init; }=[0,0,0,0];
    public LocalDungeonRoom? Room { get; init; }
    public LocalPlayerDeath? Death { get; init; }
    public uint DeathCycle { get; init; }
    public bool LastRevived { get; init; }
    public ImmutableHashSet<(byte X,byte Y)> Visited { get; init; }=ImmutableHashSet<(byte,byte)>.Empty;
    // Native START_MAP restores the client's cached scene after the first
    // confirmed load. A visit alone does not prove that the scene was created.
    public ImmutableHashSet<(byte X,byte Y)> InitializedRooms { get; init; }=ImmutableHashSet<(byte,byte)>.Empty;
    public bool InCinematicLayer { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool InCinematicInterlude { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public byte CinematicLayerIndex { get; init; }
    [JsonIgnore]
    public bool DisableCheckpoint { get; init; }
    public byte TransitionMode { get; init; }
    public ushort? LastLayerSequence { get; init; }
    // One native layer request deferred until its Wisdom or Storm Lane base
    // battle has committed all blocking deaths.
    public LocalDungeonMoveCommand? PendingWisdomLayer { get; init; }
    public ImmutableHashSet<(byte X,byte Y)> InitializedLayers { get; init; }=ImmutableHashSet<(byte,byte)>.Empty;
    public LocalDungeonRoom? Scene
    {
        get
        {
            var room=Room??Definition?.Start;
            if(!InCinematicLayer)return room;
            if(InCinematicInterlude)return room?.CinematicInterlude;
            if(CinematicLayerIndex>0&&room is not null&&!room.ExtraCinematicLayers.IsDefaultOrEmpty
                &&CinematicLayerIndex<=room.ExtraCinematicLayers.Length)
                return room.ExtraCinematicLayers[CinematicLayerIndex-1];
            return room?.CinematicLayer;
        }
    }
    public bool CreateCurrentRoom => Scene is {} room && (InCinematicInterlude||CinematicLayerIndex>0?Phase==LocalDungeonPhase.Loading
        :!(InCinematicLayer?InitializedLayers:InitializedRooms).Contains((room.X,room.Y)));
    public bool CurrentSharedRoom(LocalAccountSnapshot account,SessionSnapshot? snapshot=null)
        =>SharedPartyGeneration!=Guid.Empty&&RunId!=Guid.Empty&&Room is not null&&Definition is not null
            &&Phase is LocalDungeonPhase.Loading or LocalDungeonPhase.Ready&&Current(account)
            &&(WeiyangEntry is null||LocalOperationHopeAdmission.IsWeiyangPartyRun(this))
            &&(snapshot is null||LocalPartyDungeonGuardExecutor.CurrentSharedScene(snapshot,account,this));

    public bool Current(LocalAccountSnapshot account) => Owner == account.OwnerGuid && Epoch == account.Epoch
        && CharacterId == account.Selected?.Id && (account.Phase == LocalEntryPhase.TownReady
            ||account.Phase==LocalEntryPhase.Selected&&(LocalWeiyangEntryScene.ChannelEntrance(WeiyangEntry?.ChannelEntrance)
                ||ExileEntry?.Matches(this)==true||BlackPurgatoryEntry?.Matches(this)==true
                ||EvildomWarProof?.Current(account,this)==true||EvildomChallengeProof?.Current(account,this)==true
                ||Client110SpecialLobbyEntry))
        && Phase != LocalDungeonPhase.Idle;
}
public sealed record LocalMaterialEntryCost(
    uint MaterialItemId,
    uint MaterialCount,
    string MaterialName,
    string DungeonName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<uint> FreePassItemIds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<uint> AlternateMaterialItemIds = default)
{
    /// <summary>无限制通行证（如风暴逆鳞 flag=0 的无限制通行证 10338767/10338768），持有即可免扣材料且不消耗道具数量。</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<uint> ReusableFreePassItemIds { get; init; } = default;

    /// <summary>免疲劳通行证集合（命中时本次入场与再挑战均不扣疲劳，0 疲劳也可入场）。</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<uint> FreeFatiguePassItemIds { get; init; } = default;

    /// <summary>低优先兜底材料（如均衡仲裁者的账绑浓缩雾核 10345005、可交易无瑕雾核 10345006），仅当主材料不足时再补齐。</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<uint> FallbackMaterialItemIds { get; init; } = default;

    /// <summary>第二必需材料（如星空裂缝/超·星空裂缝除深渊派对邀请函外同时需要消耗的星空深渊灵石 10305821）。</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public uint SecondaryMaterialItemId { get; init; }

    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public uint SecondaryMaterialCount { get; init; }

    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public string SecondaryMaterialName { get; init; } = "";

    public string ShortageMessage()
        => SecondaryMaterialItemId != 0 && SecondaryMaterialCount != 0
            ? $"入场材料不足。进入{DungeonName}需要{MaterialCount}个{MaterialName}和{SecondaryMaterialCount}个{SecondaryMaterialName}。"
            : $"入场材料不足。进入{DungeonName}需要{MaterialCount}个{MaterialName}或有效入场券。";

    public bool TryPlanDebits(LocalAssetsSnapshot assets, DateTimeOffset now, out ImmutableArray<LocalAssetDebit> debits)
        => TryPlanAdmission(assets, now, fatigueAvailable: true, out debits, out _, out _);

    public bool TryPlanAdmission(
        LocalAssetsSnapshot assets,
        DateTimeOffset now,
        bool fatigueAvailable,
        out ImmutableArray<LocalAssetDebit> debits,
        out bool freeFatigue,
        out bool usedReusablePass)
    {
        debits = [];
        freeFatigue = false;
        usedReusablePass = false;
        long nowUnix = now.ToUnixTimeSeconds();
        var bagRows = LocalItemRules.All(assets)
            .Where(r => r.Location == 0 && r.Template.Kind == LocalItemKind.Stackable
                && !r.Attributes.Locked && r.Count > 0 && !LocalFixedExpirationPolicy.IsExpired(r, nowUnix))
            .OrderBy(r => r.Slot)
            .ToArray();

        bool IsFreeFatigue(uint itemId)
            => !FreeFatiguePassItemIds.IsDefaultOrEmpty && FreeFatiguePassItemIds.Contains(itemId);

        // An old save can retain closed slots and opaque cores. Check only matching
        // entry items, including reusable passes that never reach the debit path.
        bool UsableSource(LocalItemAsset row)
            => LocalItemQuickSlots.OpenInventory(row, assets) && !row.Raw119.IsDefault && !row.Detail.IsDefault
                && LocalItemRules.OrdinaryUsable(row);

        // 1. 无限制通行证优先（不消耗数量）：0 疲劳时仅匹配无限制免疲劳通行证；有疲劳时优先无限制免疲劳，其次普通无限制。
        if (!ReusableFreePassItemIds.IsDefaultOrEmpty)
        {
            LocalItemAsset? bestReusable = null;
            (int FreeFatigueRank, int HasExp, long ExpAt, int OrderIdx, ushort Slot) bestKey = default;
            for (int idx = 0; idx < ReusableFreePassItemIds.Length; idx++)
            {
                uint passId = ReusableFreePassItemIds[idx];
                bool isFree = IsFreeFatigue(passId);
                if (!fatigueAvailable && !isFree)
                    continue;
                foreach (var row in bagRows)
                {
                    if (row.Template.TemplateId != passId || !UsableSource(row))
                        continue;
                    var deadline = LocalFixedExpirationPolicy.EffectiveDeadline(row);
                    var key = (isFree ? 0 : 1, deadline.HasValue ? 0 : 1, deadline ?? long.MaxValue, idx, row.Slot);
                    if (bestReusable is null || key.CompareTo(bestKey) < 0)
                    {
                        bestReusable = row;
                        bestKey = key;
                    }
                }
            }
            if (bestReusable is not null)
            {
                freeFatigue = IsFreeFatigue(bestReusable.Template.TemplateId);
                usedReusablePass = true;
                return true;
            }
        }

        // 2. 消耗型免费/免疲劳入场券：限时最早过期优先 > 候选优先序（已按不可交易 > 账绑 > 可交易排列） > 栏位序；0 疲劳时自动筛选免疲劳券。
        if (!FreePassItemIds.IsDefaultOrEmpty)
        {
            LocalItemAsset? bestPass = null;
            (int HasExp, long ExpAt, int OrderIdx, ushort Slot) bestKey = default;
            for (int idx = 0; idx < FreePassItemIds.Length; idx++)
            {
                uint passId = FreePassItemIds[idx];
                bool isFree = IsFreeFatigue(passId);
                if (!fatigueAvailable && !isFree)
                    continue;
                foreach (var row in bagRows)
                {
                    if (row.Template.TemplateId != passId || !UsableSource(row))
                        continue;
                    var deadline = LocalFixedExpirationPolicy.EffectiveDeadline(row);
                    var key = (deadline.HasValue ? 0 : 1, deadline ?? long.MaxValue, idx, row.Slot);
                    if (bestPass is null || key.CompareTo(bestKey) < 0)
                    {
                        bestPass = row;
                        bestKey = key;
                    }
                }
            }
            if (bestPass is not null)
            {
                debits = [new LocalAssetDebit(bestPass.InstanceId, 1, bestPass)];
                freeFatigue = IsFreeFatigue(bestPass.Template.TemplateId);
                return true;
            }
        }

        if (!fatigueAvailable)
            return false;

        if (MaterialItemId == 0 || MaterialCount == 0)
            return true;

        // 3. 入场材料三段优先级：高优先活动/不可交易替代材料 -> 主材料 -> 低优先兜底材料；同段内临近过期优先。
        ulong remaining = MaterialCount;
        var builder = ImmutableArray.CreateBuilder<LocalAssetDebit>();
        var candidateOrder = new Dictionary<uint, (int Tier, int OrderIdx)>();
        int order = 0;
        if (!AlternateMaterialItemIds.IsDefaultOrEmpty)
        {
            foreach (uint altId in AlternateMaterialItemIds)
                if (altId != 0 && altId != MaterialItemId && !candidateOrder.ContainsKey(altId))
                    candidateOrder[altId] = (0, order++);
        }
        candidateOrder[MaterialItemId] = (1, order++);
        if (!FallbackMaterialItemIds.IsDefaultOrEmpty)
        {
            foreach (uint fbId in FallbackMaterialItemIds)
                if (fbId != 0 && !candidateOrder.ContainsKey(fbId))
                    candidateOrder[fbId] = (2, order++);
        }

        var orderedMaterials = bagRows
            .Where(r => candidateOrder.ContainsKey(r.Template.TemplateId) && UsableSource(r))
            .OrderBy(r => candidateOrder[r.Template.TemplateId].Tier)
            .ThenBy(r => LocalFixedExpirationPolicy.EffectiveDeadline(r) ?? long.MaxValue)
            .ThenBy(r => candidateOrder[r.Template.TemplateId].OrderIdx)
            .ThenBy(r => r.Slot);

        foreach (var row in orderedMaterials)
        {
            uint take = (uint)Math.Min(remaining, row.Count);
            if (take > 0)
            {
                builder.Add(new LocalAssetDebit(row.InstanceId, take, row));
                remaining -= take;
                if (remaining == 0)
                    break;
            }
        }
        if (remaining > 0)
            return false;
        if (SecondaryMaterialItemId != 0 && SecondaryMaterialCount != 0)
        {
            ulong secondaryRemaining = SecondaryMaterialCount;
            var secondaryMaterials = bagRows
                .Where(r => r.Template.TemplateId == SecondaryMaterialItemId && UsableSource(r))
                .OrderBy(r => LocalFixedExpirationPolicy.EffectiveDeadline(r) ?? long.MaxValue)
                .ThenBy(r => r.Slot);
            foreach (var row in secondaryMaterials)
            {
                uint take = (uint)Math.Min(secondaryRemaining, row.Count);
                if (take > 0)
                {
                    builder.Add(new LocalAssetDebit(row.InstanceId, take, row));
                    secondaryRemaining -= take;
                    if (secondaryRemaining == 0)
                        break;
                }
            }
            if (secondaryRemaining > 0)
                return false;
        }
        debits = builder.ToImmutable();
        return true;
    }
}

public enum LocalDungeonStatus { SelectorOpened, EntryStarted, EntryReplay, RoomStarted, RoomReplay, Loaded, LoadReplay, Sync, Rejected, SelectorAcknowledged, EntryResumed, SceneControl, LayerDeferred, LayerSkipped, OperationHopeSelected }
public enum LocalDungeonRejection { None, FatigueUnavailable, LevelTooLow, ChallengeFameUnavailable, WisdomTicketUnavailable, WatcherTicketUnavailable, WatcherGaugeUnavailable, OperationHopeCountUnavailable, OperationHopeCountInvalid, Client110FameUnavailable, Client110DifficultyLocked }
public sealed record LocalDungeonOutcome(LocalDungeonStatus Result, LocalAccountSnapshot Account,
    LocalDungeonState Run, bool Apply=false, string? Reason=null) : IModuleOutcome
{
    public LocalDungeonRejection Rejection { get; init; }
    public byte? RequiredEntryLevel { get; init; }
    public uint RequiredEntryTickets { get; init; }
    public string? EntryCostMessage { get; init; }
    public uint RequiredFame { get; init; }
    public byte SceneControlState { get; init; }
    public byte SceneControlKind { get; init; }
    [JsonIgnore]
    public LocalAssetsSnapshot? Assets { get; init; }
    [JsonIgnore]
    public bool RefreshAssets {get;init;}
    public LocalDungeonActorSpace? ActorSpace { get; init; }
    public LocalOculusState? Oculus { get; init; }
    public LocalOculusEntryCounts? OculusEntryCounts { get; init; }
    public LocalOperationHopeRemaining? OperationHopeRemaining { get; init; }
    public LocalRaidDungeonState? RaidDungeon {get;init;}
    public LocalRaidExecutionState? RaidExecution {get;init;}
    public ImmutableArray<StageExecutionPlan> RaidPlans {get;init;}=[];
    [JsonIgnore]
    public bool ClearSettlementState { get; init; }
    public string Status => Result.ToString();
    [JsonIgnore]
    public ImmutableArray<IModuleState> StateChanges
    {
        get
        {
            if(!Apply)return RefreshAssets&&Result!=LocalDungeonStatus.Rejected&&Assets is {} refreshed?[refreshed]:[];
            ImmutableArray<IModuleState> changes=Assets is null?[Run]:[Account,Assets,Run];
            if(ActorSpace is not null)changes=changes.Add(ActorSpace);
            if(Oculus is not null)changes=changes.Add(Oculus);
            if(RaidDungeon is not null)changes=changes.Add(RaidDungeon);
            if(RaidExecution is not null)changes=changes.Add(RaidExecution);
            // Starting a new run (or Bakal C2069 after-clear move to safe hub room)
            // ends the previous exit/retry settlement lock in the same publication.
            if(Result is LocalDungeonStatus.EntryStarted or LocalDungeonStatus.EntryResumed || ClearSettlementState)
                changes=changes.Add(LocalDungeonSettlementState.Empty).Add(LocalDungeonPendingConfirmationState.Empty);
            return changes;
        }
    }
}
public sealed record LocalDungeonSelectCommand(uint Target) : SessionCommand
{
    public bool DirectMoveReplaceActive { get; init; }
    public bool Client110Native { get; init; }
    public bool Client110WeiyangLobby { get; init; }
    [JsonIgnore] public LocalDungeonState? ExpectedPriorRun { get; init; }
}
public sealed record LocalOperationHopeSelectCommand : SessionCommand;
public sealed record LocalDungeonEnterCommand(uint Dungeon, bool NormalOptions, uint QuestHint, bool TrainingOptions=false) : SessionCommand
{
    public short DuskyOperation { get; init; }
    public byte Difficulty { get; init; }
    public ushort ChallengeStage { get; init; }
    public byte HellMode { get; init; }
    public bool MistAnomalyActive { get; init; }
    public bool DirectMoveReplaceActive { get; init; }
    [JsonIgnore] public LocalDungeonState? ExpectedPriorRun { get; init; }
    public bool ClassicHellRequested {get;init;}
    public (byte X, byte Y)? StartRoomOverride { get; init; }
    public bool AllowUnreachableStartRoom { get; init; }
    public LocalDungeonPlanningIdentity? SharedIdentity { get; init; }
    public ImmutableDictionary<uint, ImmutableArray<LocalDungeonMonster>>? ExtraMonstersByMapId { get; init; }
    public ImmutableDictionary<(byte X, byte Y), uint>? RoomMapIdOverrides { get; init; }
    public uint? ReplaceBossCode { get; init; }
    public int ActorFirstAlignModulus { get; init; } = 1;
    public int ActorFirstAlignRemainder { get; init; }
}
public sealed record LocalDungeonLoadedCommand : SessionCommand
{
    public bool? NativeRequestIsNew { get; init; }
    internal DateTimeOffset ReceivedAt { get; } = DateTimeOffset.UtcNow;
    public (Guid RunId, byte X, byte Y)? ExpectedRoom { get; init; }
}
public sealed record LocalDungeonSceneControlCommand(byte State,byte Kind) : SessionCommand;
public sealed record LocalDungeonMoveCommand(byte X,byte Y) : SessionCommand
{
    // Shared movement plans must observe the same side of a landing boundary.
    internal DateTimeOffset ReceivedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? VillageLandingSentAt { get; init; }
    public (Guid RunId, byte X, byte Y)? ExpectedRoom { get; init; }
    public bool Layer { get; init; }
    public ushort Sequence { get; init; }
    public bool PartyFollower {get;init;}
    public bool AllowBakalAfterMoveMap { get; init; }
    public ImmutableArray<LocalDungeonMonster> ExtraRoomMonsters { get; init; } = [];
}
public sealed record LocalDungeonDrainWisdomLayerCommand(Guid RunId,ushort Sequence) : SessionCommand;
public sealed record LocalDungeonSyncClearedRoomsCommand(ImmutableArray<(byte X,byte Y)> Rooms,bool MarkDungeonCleared=false) : SessionCommand;
// Explicitly supplied only by the shared admission planner, before any durable
// write. Ordinary executors retain their connection-owned random identities.
public sealed record LocalDungeonPlanningIdentity(Guid RunId,uint Seed,int ActorFirst,long StartedAtTimestamp)
{
    // Normal (zero) can be the party's final choice as well as the original request.
    internal bool PartyDifficultyResolved {get;init;}
    public byte? GuildMonsterLevel {get;init;}
    public DateTimeOffset? AdmissionTime {get;init;}
    public uint? StormLaneRoute {get;init;}
}
public static class LocalGaeBolgFloorTransition
{
    public static uint NextDungeon(LocalDungeonState? run)
        => run is { Gate: 355, Phase: LocalDungeonPhase.Ready, DungeonCleared: true, Death: null, Room.MapId: var map }
            ? (run.Definition?.Id, map) switch
            {
                (100003322u, 100008831u) => 100003323u,
                (100003323u, 100008834u) => 100003324u,
                (100003324u, 100008837u) => 100003325u,
                _ => 0
            }
            : 0;
}
public static class LocalDungeonNavigation
{
    internal sealed record RoomLayout(ImmutableArray<LocalDungeonRoom> Rooms, int ActorCount);
    // A new instance (including a prepared variant with the same dungeon ID) must validate its own rooms.
    private static readonly ConditionalWeakTable<LocalDungeonDefinition, RoomLayout> Layouts = new();

    internal static RoomLayout LayoutFor(LocalDungeonDefinition definition) => Layouts.GetValue(definition, BuildLayout);

    // PVF [sync named and boss] pairs for Memory Land.  The three named
    // encounters live in earlier rooms; after two are defeated, the final
    // room keeps only the corresponding Boss that remains.  Keep the native
    // actor slots in place and hide the other two slots so their old actor
    // identities cannot be reused for another drop.
    private static readonly ImmutableArray<(uint Named,uint Boss)> MemoryLandBossPairs=
        [(107002218,107002219),(107002220,107002221),(107002222,107002223)];

    private static bool MemoryLand(uint id)=>id==100000177;

    private static bool NamedBossDefeated(LocalDungeonState run,uint code)
    {
        if(run.Definition is not {} definition)return false;
        foreach(var room in OrderedRooms(definition))
        {
            if(room.X==definition.BossX&&room.Y==definition.BossY)continue;
            ushort first=ActorBase(run with {Room=room});
            for(int index=0;index<room.Monsters.Length;index++)
                if(room.Monsters[index].Code==code
                    &&run.DeadActors.Contains(checked((ushort)(first+index))))return true;
        }
        return false;
    }

    public static LocalDungeonRoom PrepareMemoryLandBossRoom(LocalDungeonState run,LocalDungeonRoom room)
    {
        if(run.Definition is not {} definition||!MemoryLand(definition.Id))return room;
        var finalRoom=OrderedRooms(definition).Single(r=>r.X==definition.BossX&&r.Y==definition.BossY);
        // Synthetic/legacy definitions may expose the Memory Land dungeon id
        // without its three native boss pairs. Leave those resources untouched;
        // the one-survivor rule applies when the PVF actually declares the pair set.
        if(!finalRoom.Monsters.Any(monster=>MemoryLandBossPairs.Any(pair=>pair.Boss==monster.Code)))return room;
        var remaining=MemoryLandBossPairs.Where(pair=>!NamedBossDefeated(run,pair.Named)).ToArray();
        if(room.X!=definition.BossX||room.Y!=definition.BossY)
        {
            // Once two committed named deaths select the final boss, its named
            // counterpart must not be generated again in an earlier room.
            // Preserve the slot and all ordinary spawns; this is not a death.
            if(remaining.Length!=1)return room;
            uint reserved=remaining[0].Named;
            return room with {Monsters=room.Monsters.Select(monster=>monster.Code==reserved
                ?new LocalDungeonMonster(0,1,0,false){Dummy=true}:monster).ToImmutableArray()};
        }
        if(remaining.Length!=1)
            throw new InvalidDataException("Memory Land final Boss requires exactly two named Bosses defeated");
        uint selected=remaining[0].Boss;ushort first=ActorBase(run with {Room=room});
        int selectedIndex=-1;
        for(int index=0;index<room.Monsters.Length;index++)
            if(room.Monsters[index].Code==selected&&room.Monsters[index].Type==3&&!room.Monsters[index].Dummy)
            {selectedIndex=index;break;}
        if(selectedIndex<0)throw new InvalidDataException("Memory Land final Boss is absent from the PVF room");
        bool selectedAlreadyDead=run.DeadActors.Contains(checked((ushort)(first+selectedIndex)));
        var monsters=room.Monsters.Select((monster,index)=>
            monster.Type==3&&MemoryLandBossPairs.Any(pair=>pair.Boss==monster.Code)
                ?monster.Code==selected&&!selectedAlreadyDead?monster:new LocalDungeonMonster(0,1,0,false){Dummy=true}
                :monster).ToImmutableArray();
        return room with {Monsters=monsters};
    }

    public static IEnumerable<LocalDungeonRoom> Scenes(IEnumerable<LocalDungeonRoom> rooms)
    {
        foreach(var r in rooms)
        {
            yield return r;
            if(r.CinematicInterlude is {} middle)yield return middle;
            if(r.CinematicLayer is {} layer)yield return layer;
            if(!r.ExtraCinematicLayers.IsDefaultOrEmpty)
                foreach(var extra in r.ExtraCinematicLayers)yield return extra;
        }
    }
    public static ImmutableArray<LocalDungeonRoom> OrderedRooms(LocalDungeonDefinition definition) => LayoutFor(definition).Rooms;

    private static RoomLayout BuildLayout(LocalDungeonDefinition definition)
    {
        if(definition.Rooms.GroupBy(r=>(r.X,r.Y)).Any(g=>g.Count()!=1)
            || definition.Rooms.Any(r=>r.X==definition.Start.X&&r.Y==definition.Start.Y&&r!=definition.Start))
            throw new InvalidDataException("Dungeon room coordinates are ambiguous");
        var rooms=new[]{definition.Start}.Concat(definition.Rooms.Where(r=>r.X!=definition.Start.X||r.Y!=definition.Start.Y)
            .OrderBy(r=>r.Y).ThenBy(r=>r.X)).ToImmutableArray();
        // FFFF is a native sentinel; reserve it instead of wrapping a later
        // room's actors onto a previously allocated network key.
        var scenes=Scenes(rooms).ToArray();
        if(scenes.Any(r=>r.Monsters.Any(m=>m.WatcherIntruder&&(!LocalWatcherRules.Supported(definition.Id)
            ||definition.WatcherReward?.Intruder is not {} intruder||m.Code!=intruder.Code||m.Type!=intruder.Kind
            ||m.Level!=135||m.Dummy||m.HellPhase!=0||m.AiScriptIndex is not null||m.NativeSpawnIndex is not null))))
            throw new InvalidDataException("Watcher native intruder differs from its frozen admission plan");
        if(rooms.Any(r=>r.CinematicInterlude is not null&&!LocalWisdomStory.OculusSequence(definition,r)&&!LocalWisdomStory.LotusMirrorSequence(definition,r)&&!LocalWisdomStory.SolidarisBirdieSequence(definition,r)
            ||r.CinematicLayer is {} layer&&(layer.CinematicLayer is not null||layer.CinematicInterlude is not null||!layer.ExtraCinematicLayers.IsDefaultOrEmpty||layer.X!=r.X||layer.Y!=r.Y
                ||layer.MapId==r.MapId||!layer.Monsters.IsEmpty&&definition.Id!=100000326&&!LocalDungeonScriptTerminal.SharedAwakeningLayer(definition,r)&&!LocalNoireCinematic.SharedLayer(definition,r)&&!LocalWisdomStory.Layer(definition,r)&&!LocalWisdomStory.LotusMirrorSequence(definition,r)&&!LocalWeiyangStory.Layer(definition,r)&&!LocalStormLaneStory.Layer(definition,r)&&!LocalSkyTowerFinaleStory.Layer(definition,r)&&!LocalAventusStory.Layer(definition,r)
                ||layer.Companions.Any(c=>c.CreditsPlayerKills))
            ||!r.ExtraCinematicLayers.IsDefaultOrEmpty&&(r.CinematicLayer is null||r.ExtraCinematicLayers.Any(extra=>
                extra.CinematicLayer is not null||extra.CinematicInterlude is not null||!extra.ExtraCinematicLayers.IsDefaultOrEmpty
                ||extra.X!=r.X||extra.Y!=r.Y||extra.MapId==r.MapId||!extra.Monsters.IsEmpty||extra.Companions.Any(c=>c.CreditsPlayerKills)))))
            throw new InvalidDataException("Cinematic layer must be a distinct noncombat scene in the same room");
        if(rooms.Length>256 || scenes.Any(r=>r.Monsters.Length+r.Companions.Length>byte.MaxValue
                ||r.Monsters.Any(m=>m.HellPhase!=0&&(!(definition.Id==LocalWisdomRules.Dungeon&&m.HellPhase is 1 or 2 or 3 or 8
                    ||definition.Id==LocalDungeonCombatRules.ArbitratorDungeonId&&m.HellPhase is 1 or 2
                    ||LocalMistHellpartyRules.IsMistDungeon(definition.Id)&&m.HellPhase is 1 or 2
                    ||LocalHarlemHellRules.IsSupportedDungeon(definition.Id)&&m.HellPhase is 1 or 2
                    ||definition is {ClassicHellActive:true,ClassicHell:{} hell}&&r.X==hell.X&&r.Y==hell.Y
                        &&hell.Room.Monsters.Contains(m))
                    ||m.AiScriptIndex is not null||m.NativeSpawnIndex is not null))
                ||r.Companions.Any(c=>c.Code==0||c.Level==0||c.Type!=5||c.ScriptIndex>=64)
                ||r.Monsters.Any(m=>m.AiScriptIndex is {} index&&(index>=64||m.Code==0||m.Level==0||m.Type is not (0 or 3)||!m.BlocksRoom))
                ||r.Monsters.Any(m=>m.NativeSpawnIndex is {} source&&(source<10000||source>=20000||m.AiScriptIndex is not null
                    ||m.Code==0||m.Level==0||m.Type>3||!m.BlocksRoom))
                ||r.Monsters.Any(m=>m.SpecialPassiveObjectIndex is {} slot&&(slot>127||m.HellPhase!=0&&!(definition.ClassicHellActive&&definition.ClassicHell is {} encounter
                       &&r.X==encounter.X&&r.Y==encounter.Y)||m.AiScriptIndex is not null
                    ||m.NativeSpawnIndex is not null||m.Code==0||m.Level==0||m.Type>3||!m.BlocksRoom))
                ||r.Monsters.Where(m=>m.AiScriptIndex is not null).Select(m=>m.AiScriptIndex!.Value)
                    .Concat(r.Companions.Select(c=>c.ScriptIndex)).GroupBy(index=>index).Any(group=>group.Count()!=1)))
            throw new InvalidDataException("Dungeon actor identity space is exhausted");
        int actorCount=rooms.Sum(r=>RoomActorStride(definition,r));
        if(actorCount>ushort.MaxValue-402)throw new InvalidDataException("Dungeon actor identity space is exhausted");
        return new(rooms,actorCount);
    }
    private const int BakalCorridorReservedInvaderSlots=4;
    // DNF.exe 0x471f5a0 -> 0x45d1720 固定返回常量 8：怪物控权按 abs(ActorId) % 8 计算，
    // 步进取 8 确保巴卡尔正殿 100003149 的 (1,1) 与 (1,5) 双阶段 Boss 对 8 同余并一致归属队长物理槽位。
    private const int BakalPalaceActorAlignStep=8;
    private static bool IsBakalInvaderCorridor(LocalDungeonDefinition definition)
        =>definition.Id is 100003160u or 100003161u or 100003162u;
    private static int RoomMonsterSlots(LocalDungeonDefinition definition,LocalDungeonRoom item)
    {
        if(definition.Id==100003219u)
        {
            int ordinary=item.Monsters.Count(m=>m.Code is not (109015119u or 109015117u or 109015118u or 109015128u or 109015126u or 109015127u));
            return Math.Max(item.Monsters.Length,ordinary+2);
        }
        if(!IsBakalInvaderCorridor(definition))return item.Monsters.Length;
        int baseMonsters=0;
        for(int i=0;i<item.Monsters.Length;i++)
            if(item.Monsters[i].Code is not (109014471u or 109014479u))baseMonsters++;
        return Math.Max(item.Monsters.Length,baseMonsters+BakalCorridorReservedInvaderSlots);
    }
    private static int RoomActorStride(LocalDungeonDefinition definition,LocalDungeonRoom item)
    {
        int layerMonsters=LocalAventusStory.Layer(definition,item)||LocalWisdomStory.Layer(definition,item)||LocalWisdomStory.LotusMirrorSequence(definition,item)||LocalWeiyangStory.Layer(definition,item)
            ||LocalStormLaneStory.Layer(definition,item)||LocalSkyTowerOpeningStory.Layer(definition,item)||LocalSkyTowerFinaleStory.Layer(definition,item)?item.CinematicLayer!.Monsters.Length:0;
        int sharedCount=SkyTowerCombatLayer(definition,item) is {} shared
            ?Math.Max(item.Monsters.Length+item.Companions.Length,shared.Monsters.Length+shared.Companions.Length):0;
        int stride=sharedCount!=0?sharedCount
            :RoomMonsterSlots(definition,item)+item.Companions.Length+(item.CinematicLayer?.Companions.Length??0)+layerMonsters
                +(item.CinematicInterlude is {} middle?middle.Monsters.Length+middle.Companions.Length:0);
        if(definition.Id==100003149u&&stride>0)
            stride=((stride+BakalPalaceActorAlignStep-1)/BakalPalaceActorAlignStep)*BakalPalaceActorAlignStep;
        return stride;
    }
    /// <summary>
    /// 计算副本首要 Boss（优先取起点房内 Boss，否则取 Boss 房内首只 Boss）相对 ActorFirst 的偏移量。
    /// 用于多人组队时把 Boss 的 ActorId 对齐到队长控制权槽位（abs(ActorId) % 8 == leaderSlot）。
    /// </summary>
    public static bool TryPrimaryBossActorOffset(LocalDungeonDefinition definition,out int offset)
    {
        var layout=LayoutFor(definition);
        int roomOffset=0;
        int? fallbackBossOffset=null;
        foreach(var item in layout.Rooms)
        {
            bool isStart=item.X==definition.Start.X&&item.Y==definition.Start.Y;
            bool isBossRoom=item.X==definition.BossX&&item.Y==definition.BossY;
            if(isStart||isBossRoom)
            {
                for(int i=0;i<item.Monsters.Length;i++)
                {
                    var m=item.Monsters[i];
                    if(m.Type==3&&m.BlocksRoom&&!m.Dummy)
                    {
                        if(isStart)
                        {
                            offset=roomOffset+i;
                            return true;
                        }
                        fallbackBossOffset??=roomOffset+i;
                        break;
                    }
                }
            }
            roomOffset=checked(roomOffset+RoomActorStride(definition,item));
        }
        if(fallbackBossOffset is {} found)
        {
            offset=found;
            return true;
        }
        offset=0;
        return false;
    }
    public static LocalDungeonRoom Destination(LocalDungeonState run,byte x,byte y)
        =>Destination(run,x,y,DateTimeOffset.UtcNow);

    internal static LocalDungeonRoom Destination(LocalDungeonState run,byte x,byte y,DateTimeOffset receivedAt,DateTimeOffset? landingSentAt=null)
    {
        var room=run.Room??run.Definition?.Start??throw new InvalidDataException("Current room is missing");
        if(room.X==x&&room.Y==y)return room;
        if(room.MapId==16408&&run.VillageElevator is {} elevator)
        {
            byte exitSide=elevator.OpenExitAt(receivedAt,landingSentAt);
            if(exitSide==0||y!=room.Y||x!=room.X+(exitSide==LocalVillageElevator.Right?1:-1))
                throw new InvalidDataException("The requested village elevator exit is closed");
        }
        // A room with blockers needs a clear fact published with the permanent
        // death receipts. Native movement/report fields cannot mint that fact.
        // Exception: 110CN Ispins 3x3 mechanic dragons (Nemaug 100002987 / Nagor 100002988)
        // open surrounding mechanic rooms while the center boss is still alive.
        var definition=run.Definition!;
        bool ispinsMechanicMove=definition.Id is 100002987u or 100002988u||definition.AllowMoveWithLivingMonsters;
        if(!ispinsMechanicMove&&room.Monsters.Any(m=>m.BlocksRoom)&&!run.ClearedRooms.Contains((room.X,room.Y)))
            throw new InvalidDataException("The current room has uncommitted blocking spawns");
        if((definition.Abaddon||definition.OperationHope is null)
            &&definition.Warps.Any(w=>(w.SourceX==room.X||w.SourceX==byte.MaxValue)&&(w.SourceY==room.Y||w.SourceY==byte.MaxValue)&&w.DestinationX==x&&w.DestinationY==y))
            return OrderedRooms(definition).Single(r=>r.X==x&&r.Y==y);
        (int exit,int entry)=(x-room.X,y-room.Y) switch {(1,0)=>(1,4),(0,-1)=>(2,8),(-1,0)=>(4,1),(0,1)=>(8,2),_=>(0,0)};
        var target=OrderedRooms(definition).SingleOrDefault(r=>r.X==x&&r.Y==y);
        if(definition.OperationHope is {} hope)
        {
            bool warp=definition.Warps.Any(w=>w.SourceX==room.X&&w.SourceY==room.Y&&w.DestinationX==x&&w.DestinationY==y);
            if(target is null||!hope.IsMapMove(room,target,warp))
                throw new InvalidDataException("The requested map is outside the current Operation Hope branch");
            if(warp)return target;
        }
        if(target is null||exit==0||(room.Gates&exit)==0||(target.Gates&entry)==0)throw new InvalidDataException("No connected ordinary room");
        return LocalSkyTowerFinaleStory.Destination(run,LocalSkyTowerOpeningStory.Destination(run,LocalStormLaneStory.Destination(run,target)));
    }
    /// <summary>
    /// 检验从指定房间出发，是否可通过有效双向门连通路径抵达本副本 Boss 房（起点即 Boss 房时返回 true）。
    /// 用于过滤巴卡尔四龙/守门将 (0,0) 等与主战斗图物理隔断的观察/复活死房，避免覆盖有效出生点。
    /// </summary>
    public static bool CanReachBossByGates(LocalDungeonDefinition definition,LocalDungeonRoom origin)
    {
        if(origin.X==definition.BossX&&origin.Y==definition.BossY)return true;
        var byPos=new Dictionary<(byte,byte),LocalDungeonRoom>(definition.Rooms.Length);
        foreach(var r in definition.Rooms)byPos[(r.X,r.Y)]=r;
        if(!byPos.ContainsKey((origin.X,origin.Y)))return false;
        var visited=new HashSet<(byte,byte)>{(origin.X,origin.Y)};
        var queue=new Queue<(byte,byte)>();
        queue.Enqueue((origin.X,origin.Y));
        ReadOnlySpan<(int Dx,int Dy,byte Exit,byte Entry)> dirs=[(1,0,1,4),(0,-1,2,8),(-1,0,4,1),(0,1,8,2)];
        while(queue.Count>0)
        {
            var cur=queue.Dequeue();
            var room=byPos[cur];
            foreach(var (dx,dy,ex,en) in dirs)
            {
                int nx=cur.Item1+dx,ny=cur.Item2+dy;
                if(nx<0||ny<0||nx>byte.MaxValue||ny>byte.MaxValue)continue;
                var next=((byte)nx,(byte)ny);
                if(!visited.Contains(next)&&byPos.TryGetValue(next,out var nr)
                    &&(room.Gates&ex)!=0&&(nr.Gates&en)!=0)
                {
                    if(next.Item1==definition.BossX&&next.Item2==definition.BossY)return true;
                    visited.Add(next);
                    queue.Enqueue(next);
                }
            }
        }
        return false;
    }
    internal static LocalDungeonRoom? SkyTowerCombatLayer(LocalDungeonDefinition definition,LocalDungeonRoom room)
        =>definition is {Id:100000326,MazeIndex:5,BossY:0}
            &&(definition.BossX==2||definition is {Client110RelaxedStory:true,BossX:3})
            &&definition.QuestConnections.SetEquals([12308])
            &&room is {Y:0,MapId:100001177,CinematicLayer:{Y:0,MapId:100001178} layer}
            &&room.X==definition.BossX&&layer.X==room.X?layer:null;
    public static ushort ActorBase(LocalDungeonState run)
    {
        var room=run.Room??run.Definition!.Start;
        var layout=LayoutFor(run.Definition!);
        int offset=run.ActorFirst;
        if(offset<402 || (long)offset+layout.ActorCount>ushort.MaxValue)
            throw new InvalidDataException("Dungeon run actor range is invalid");
        foreach(var item in layout.Rooms)
        {
            int layerMonsters=LocalAventusStory.Layer(run.Definition,item)||LocalWisdomStory.Layer(run.Definition,item)||LocalWisdomStory.LotusMirrorSequence(run.Definition,item)||LocalWeiyangStory.Layer(run.Definition,item)
                ||LocalStormLaneStory.Layer(run.Definition,item)||LocalSkyTowerOpeningStory.Layer(run.Definition,item)||LocalSkyTowerFinaleStory.Layer(run.Definition,item)?item.CinematicLayer!.Monsters.Length:0;
            if(item.X==room.X&&item.Y==room.Y)
            {
                if(item.CinematicInterlude is {} middle)
                {
                    int baseSlots=item.Monsters.Length+item.Companions.Length;
                    if(room.MapId==middle.MapId)return checked((ushort)(offset+baseSlots));
                    if(room.MapId==item.CinematicLayer!.MapId)
                        return checked((ushort)(offset+baseSlots+middle.Monsters.Length+middle.Companions.Length));
                }
                return checked((ushort)(offset+
                    (layerMonsters>0&&room.MapId==item.CinematicLayer!.MapId?item.Monsters.Length+item.Companions.Length:0)));
            }
            // This registered battle layer reuses its base scene's actor origin,
            // but its longer spawn list must not overlap another grid room.
            // Bakal invader corridors also reserve fixed tail slots per room so
            // dynamically appended ExtraRoomMonsters never shift later rooms or collide
            // with previously recorded DeadActors.
            offset=checked(offset+RoomActorStride(run.Definition!,item));
        }
        throw new InvalidDataException("Room actor range is unavailable");
    }
    public static ushort SceneActorBase(LocalDungeonState run)
    {
        var room=run.Room??run.Definition!.Start;
        if(run.InCinematicLayer&&room.CinematicInterlude is not null)
            return ActorBase(run with {Room=run.Scene});
        // 剧情战斗舞台层（天空之城下层颠倒的世界）在 Loaded 后会把 Room 换成舞台层；
        // 客户端生成怪物时用的 actor 键必须与换层后的 ActorBase 一致。
        if(run.InCinematicLayer&&run.Definition!.Id==100000326&&room.CinematicLayer?.MapId==100001178U)return ActorBase(run);
        return checked((ushort)(ActorBase(run)
            +(run.InCinematicLayer&&!LocalDungeonScriptTerminal.SharedAwakeningLayer(run.Definition,room)
                &&!LocalNoireCinematic.SharedLayer(run.Definition,room)
                ?(room.Monsters.Length+room.Companions.Length):0)));
    }
}

/// <summary>Transient run owned by the existing serial session. Town is the durable reconnect point;
/// entry and first room visits charge fatigue through the shared prepared asset transaction.</summary>
public sealed class LocalDungeonExecutor(ILocalEntryStore store, ILocalTownRoutes towns,
    ILocalDungeonCatalog catalog, ICommandExecutor entry,ILocalAssetsStore? assetsStore=null,
    ILocalQuestCatalog? quests=null,bool clientDelegatedCombat=false,ILocalDungeonLuckPolicy? luck=null,
    ILocalWatcherEquipmentCatalog? watcherEquipment=null,LocalDungeonPlanningIdentity? planningIdentity=null,
    ILocalGuildDungeonStore? guildStore=null,ILocalGuildDungeonCatalog? guildCatalog=null,ILocalCollectBoxes? collectBoxes=null,
    Func<LocalAccountSnapshot,LocalCharacter,LocalAssetsSnapshot?,uint>? client110Fame=null,
    bool disableOrdinaryCheckpoints=false,Func<uint,LocalItemTemplate?>? itemTemplates=null) : ICommandExecutor
{
    public async ValueTask<CommandEffect> ExecuteAsync(SessionCommand command, CommandContext context, CancellationToken token)
    {
        if(command is LocalAbaddonViewCommand)
        {
            var owner=context.Snapshot.Get<LocalAccountSnapshot>()??throw new InvalidDataException("Abaddon view has no owner");
            if(assetsStore is null||!LocalEntryRules.Owns(owner,context.SessionId))throw new LocalEntryLeaseException();
            var history=await assetsStore.ReadAbaddonHistoryAsync(owner,token);long day=LocalAbaddonRules.Day(history,DateTimeOffset.UtcNow);
            return new("LocalAbaddon",new LocalAbaddonViewOutcome(history.Select(row=>LocalAbaddonRules.Progress(row,day)).ToImmutableArray()));
        }
        var account=context.Snapshot.Get<LocalAccountSnapshot>();
        var run=context.Snapshot.Get<LocalDungeonState>() ?? LocalDungeonState.Empty;
        if(command is LocalDungeonResumeCommand resume)
        {
            if(account?.Selected?.Gameplay.DungeonCheckpoint is not {} checkpoint||account.Phase!=LocalEntryPhase.TownReady
                ||context.Snapshot.Get<LocalChannelState>() is not {Kind:LocalChannelKind.Town,Ready:true}
                ||run.Phase!=LocalDungeonPhase.Idle||assetsStore is null||!LocalEntryRules.Owns(account,context.SessionId))
                return new("LocalDungeon",new LocalDungeonOutcome(LocalDungeonStatus.Rejected,account??LocalAccountSnapshot.Empty(context.SessionId),run,Reason:"No ordinary checkpoint ready for recovery"));
            await store.ValidateLocalCharacterAsync(account,token);
            var stock=await assetsStore.ReadAssetsAsync(account,token);LocalAssetsRules.Validate(stock,account);
            if(resume.DiscardOnly||checkpoint.IsLegacyStormWrath())
            {
                var cleared=account.Selected with {Gameplay=account.Selected.Gameplay with {DungeonCheckpoint=null}};
                var write=await assetsStore.PrepareGameplayChangeAsync(account,stock,cleared,stock,token);
                try
                {
                    LocalPreparedGameplayProof.Validate(write,account,stock,cleared,stock);
                    var success=new CommandEffect("LocalDungeon",new LocalDungeonOutcome(LocalDungeonStatus.Rejected,write.ProposedAccount,LocalDungeonState.Empty,true,Reason:"Ordinary dungeon checkpoint discarded on reconnect"){Assets=write.ProposedAssets});
                    return new("LocalDungeon",Prepared:new LocalDungeonPreparedEffect(write,success,new("LocalDungeon",new LocalDungeonOutcome(LocalDungeonStatus.Rejected,account,run,Reason:"Checkpoint discard commit rolled back"))));
                }
                catch{write.Dispose();throw;}
            }
            try
            {
                var restored=checkpoint.Restore(account,catalog);
                var allocation=new LocalDungeonActorSpace(context.SessionId,restored.ActorFirst).Reserve(context.SessionId,restored.Definition!);
                if(allocation.First!=restored.ActorFirst)throw new InvalidDataException("Recovered actor allocation no longer matches its persistent proof");
                foreach(var actor in restored.DeadActors)
                {
                    var source=LocalDungeonStoryLayers.CombatRooms(restored.Definition!)
                        .FirstOrDefault(room=>actor>=LocalDungeonNavigation.ActorBase(restored with {Room=room})
                            &&actor<LocalDungeonNavigation.ActorBase(restored with {Room=room})+room.Monsters.Length)
                        ??throw new InvalidDataException("Recovered death has no prepared source actor");
                    _=LocalDungeonCombatRules.ReadCommittedDeath(account,stock,restored,source,actor);
                }
                foreach(var drop in restored.GroundDrops.Values)
                {
                    if(LocalLostLandObjectDrops.IsBoxDrop(drop))
                    {
                        var sourceRoom=restored.Definition!.Rooms.Prepend(restored.Definition.Start).First(r=>r.X==drop.RoomX&&r.Y==drop.RoomY);
                        if(LocalNativeSpecialObjectDrops.IsDrop(drop))LocalNativeSpecialObjectDrops.ValidatePublished(restored,sourceRoom,drop);
                        if(stock.Receipts.ContainsKey(LocalDungeonDropRules.PickupKey(restored,sourceRoom,drop.ObjectKey)))
                            throw new InvalidDataException("Recovered ground item differs from its unconsumed committed reward");
                        continue;
                    }
                    var source=LocalDungeonStoryLayers.CombatRooms(restored.Definition!)
                        .FirstOrDefault(r=>r.X==drop.RoomX&&r.Y==drop.RoomY&&LocalDungeonDropRules.ContainsGroundActor(restored,r,drop.MonsterActor))
                        ??restored.Definition!.Rooms.Prepend(restored.Definition.Start).First(r=>r.X==drop.RoomX&&r.Y==drop.RoomY);
                    var origin=LocalDungeonDropRules.ReadCommittedGroundOrigin(account,stock,restored,source,drop.MonsterActor);
                    if(!origin.Drops.Contains(drop)||stock.Receipts.ContainsKey(LocalDungeonDropRules.PickupKey(restored,source,drop.ObjectKey)))
                        throw new InvalidDataException("Recovered ground item differs from its unconsumed committed reward");
                }
                restored=LocalLostLandObjectDrops.SealRoom(restored,restored.Room??restored.Definition!.Start,account.Selected!.Id,itemTemplates);
                return new("LocalDungeon",new LocalDungeonOutcome(LocalDungeonStatus.EntryResumed,account,restored,true)
                    {Assets=stock,ActorSpace=allocation.Next});
            }
            catch(Exception error) when(error is InvalidDataException or JsonException or FormatException or OverflowException)
            {return new("LocalDungeon",new LocalDungeonOutcome(LocalDungeonStatus.Rejected,account,run,Reason:error.Message));}
        }
        bool current=account is not null && run.Current(account);
        bool dungeonCommand=command is LocalDungeonSelectCommand or LocalOperationHopeSelectCommand or LocalDungeonEnterCommand or LocalDungeonLoadedCommand or LocalDungeonMoveCommand or LocalDungeonSceneControlCommand or LocalDungeonDrainWisdomLayerCommand or LocalDungeonSyncClearedRoomsCommand;
        bool loading=current && run.Phase is LocalDungeonPhase.Loading or LocalDungeonPhase.Ready;
        if (!dungeonCommand && !(loading && command is LocalTownSyncCommand or LocalPositionCommand or LocalMotionCommand))
            return await entry.ExecuteAsync(command,context,token);
        if(account?.Selected is not { } character || !LocalEntryRules.Owns(account,context.SessionId))
            throw new LocalEntryLeaseException();
        // The shared account lease is checked even though this entry changes no durable asset.
        await store.ValidateLocalCharacterAsync(account,token);
        token.ThrowIfCancellationRequested();
        var receiptCandidate=context.Snapshot.Get<LocalAssetsSnapshot>();
        if(receiptCandidate?.BelongsTo(account)!=true)receiptCandidate=null;
        LocalAssetsSnapshot? refreshedAssets=null;
        async Task<LocalAssetsSnapshot> ReadAssets()
        {
            // An older coordinate revision may still carry the current immutable
            // receipt seal. Storage rechecks its generation and every read fact.
            var previous=receiptCandidate;
            var read=await assetsStore!.ReadAssetsAsync(account,previous,token);
            token.ThrowIfCancellationRequested();
            LocalAssetsRules.Validate(read,account);
            if(previous?.Current(account)==true&&previous.LastMove is {} replay&&LocalItemRules.SameAssets(previous,read))
                read=read with {LastMove=replay};
            receiptCandidate=refreshedAssets=read;
            return read;
        }
        CommandEffect Result(LocalDungeonStatus status, LocalDungeonState state, bool apply=false, string? reason=null,LocalDungeonActorSpace? actorSpace=null,
            LocalDungeonRejection rejection=LocalDungeonRejection.None,byte? requiredEntryLevel=null)
            => new("LocalDungeon",new LocalDungeonOutcome(status,account,state,apply,reason){ActorSpace=actorSpace,Rejection=rejection,RequiredEntryLevel=requiredEntryLevel,
                Assets=status==LocalDungeonStatus.Rejected?null:refreshedAssets,
                RefreshAssets=refreshedAssets is not null&&status is LocalDungeonStatus.SelectorAcknowledged or LocalDungeonStatus.EntryReplay or LocalDungeonStatus.RoomReplay});
        var expectedPriorRun = command switch
        {
            LocalDungeonSelectCommand select => select.ExpectedPriorRun,
            LocalDungeonEnterCommand enter => enter.ExpectedPriorRun,
            _ => null
        };
        if (expectedPriorRun is not null && !ReferenceEquals(expectedPriorRun, run))
            return Result(LocalDungeonStatus.Rejected, run, reason: "Dungeon state changed before managed admission");

        CommandEffect Unavailable(uint target,string reason)
        {
            var specialChannel=context.Snapshot.Get<LocalChannelState>() is {Kind:LocalChannelKind.SpecialLobby,Ready:true,Position:{} pt} sp
                &&LocalSpecialChannelRules.IsClient110(sp.SpecialChannelId)?sp:null;
            int? unavailableGate=specialChannel is {Position:{} spPt}
                ?(towns.DungeonGate(spPt.Town,spPt.Area)??LocalSpecialChannelRules.Client110DungeonGate(specialChannel.SpecialChannelId))
                :towns.DungeonGate(character.Town,character.Area);
            byte? required=unavailableGate is {} gate?catalog.MinimumEntryLevel(gate,target,character):null;
            bool tooLow=required is {} minimum && character.Level<minimum;
            return Result(LocalDungeonStatus.Rejected,run,reason:reason,
                rejection:tooLow?LocalDungeonRejection.LevelTooLow:LocalDungeonRejection.None,requiredEntryLevel:tooLow?required:null);
        }
        async ValueTask<CommandEffect> Selector(LocalDungeonStatus status,LocalDungeonState state,uint target,bool apply=false)
        {
            // Read-only feedback also covers the native target handshake, which
            // must not reopen NOTI27 or create an admission/fee transaction.
            uint required=0;
            // Gate 350 also lists Storm's Wrath and the Arbitrator. A generic C15 there
            // does not select Wisdom. Keep the legacy gate 182 opening notice.
            bool previewWisdom=target==LocalWisdomRules.Dungeon||target==0&&state.Gate==LocalWisdomRules.Gate;
            if(previewWisdom&&LocalWisdomRules.SupportedGate(state.Gate)&&state.Permissions.Contains(LocalWisdomRules.Dungeon)&&assetsStore is not null)
            {
                LocalDungeonDefinition? preview=null;
                try{preview=catalog.GetForCharacter(state.Gate,LocalWisdomRules.Dungeon,character,0,[],0);}
                catch(InvalidDataException){/* Unavailable resources are not a material shortage. */}
                if(preview is {EntryTicketCount:>0})
                {
                    var selectorAssets=await ReadAssets();
                    if(!LocalWisdomRules.TryEntryDebits(selectorAssets,preview.EntryTicketCount,preview.WisdomPasses,out _,preview.WisdomMaterials,preview.ExtraWisdomMaterialIds))
                        required=preview.EntryTicketCount;
                }
            }
            LocalOperationHopeRemaining? hopeRemaining=null;
            if(state.Gate==LocalOperationHopeLayout.Gate&&state.Permissions.Contains(LocalOperationHopeLayout.Dungeon)
                &&catalog.GetForCharacter(state.Gate,LocalOperationHopeLayout.Dungeon,character,0,[],2)?.OperationHopeQuota is {} quota)
                hopeRemaining=LocalOperationHopeAdmission.Remaining(character.Gameplay,quota,DateTimeOffset.UtcNow);
            return new("LocalDungeon",new LocalDungeonOutcome(status,account,state,apply){RequiredEntryTickets=required,OperationHopeRemaining=hopeRemaining,
                Assets=refreshedAssets,RefreshAssets=refreshedAssets is not null});
        }
        if(command is LocalDungeonDrainWisdomLayerCommand drain)
        {
            if(!current||run.RunId!=drain.RunId||run.PendingWisdomLayer is not {} pending||pending.Sequence!=drain.Sequence
                ||run.Phase!=LocalDungeonPhase.Ready||run.Room is not {} source
                ||(LocalAventusStory.Layer(run.Definition,source)?!LocalAventusStory.BattleEnded(run)
                    :run.InCinematicLayer||!(LocalWisdomStory.Layer(run.Definition,source)||LocalStormLaneStory.Layer(run.Definition,source)||LocalSkyTowerOpeningStory.Layer(run.Definition,source))
                        ||!run.ClearedRooms.Contains((source.X,source.Y))))
                return Result(LocalDungeonStatus.LayerSkipped,run);
            command=pending;
        }
        bool weiyangBacktrack=run.WeiyangEntry is not null&&run.DungeonCleared
            &&command is LocalDungeonMoveCommand or LocalDungeonLoadedCommand;
        bool directMoveReplace=command is LocalDungeonSelectCommand {DirectMoveReplaceActive:true}
            or LocalDungeonEnterCommand {DirectMoveReplaceActive:true}
            or LocalDungeonMoveCommand {AllowBakalAfterMoveMap:true};
        bool storyExit=run.Definition is {Id:400000186,Client110RelaxedStory:true}&&run.DungeonCleared
            &&LocalWeiyangStory.TerminalRoom(run)
            &&(run.InCinematicLayer&&command is LocalDungeonMoveCommand {Layer:true,X:6,Y:1}
                ||!run.InCinematicLayer&&run.TransitionMode==2&&command is LocalDungeonLoadedCommand);
        if(dungeonCommand&&!weiyangBacktrack&&!storyExit&&!directMoveReplace&&context.Snapshot.Get<LocalDungeonSettlementState>() is {} settlement
            &&settlement.Current(account,run))
        {
            // Scene control is an appearance-only echo. After the result UI freezes
            // the run, repeated native C191 packets must not be rejected as progress.
            if(command is LocalDungeonSceneControlCommand {State:<=1} control
                &&(control.Kind is 0 or 1 or 3||control.Kind==2&&run.Definition is {Client110RelaxedStory:true}))
                return new("LocalDungeon",new LocalDungeonOutcome(LocalDungeonStatus.SceneControl,account,run,false,
                    "Scene control after settlement"){SceneControlState=control.State,SceneControlKind=control.Kind});
            return Result(LocalDungeonStatus.Rejected,run,reason:"The run is already in settlement");
        }
        if(loading && command is LocalTownSyncCommand)return Result(LocalDungeonStatus.Sync,run);
        if(loading && command is LocalPositionCommand or LocalMotionCommand)
            return new("LocalDungeonMotion",new LocalEntryOutcome(LocalEntryStatus.DungeonMotionObserved,account));
        var channel=context.Snapshot.Get<LocalChannelState>();
        var recovery=context.Snapshot.Get<LocalTownRecovery>();
        bool pendingRecovery=recovery?.Current(account)==true;
        // The native Weiyang selector can arrive immediately after the C72 return.
        // Acknowledge the UI request while leaving placement and C1782 admission intact.
        if(command is LocalDungeonSelectCommand {Client110WeiyangLobby:true,Target:0}
            &&run==LocalDungeonState.Empty
            &&channel is {Position:{} weiyangPoint}
            &&LocalWeiyangEntryScene.ChannelEntrance(weiyangPoint)
            &&LocalWeiyangEntryScene.PartyLobby(account,channel,requirePlacement:false)
            &&(!pendingRecovery&&!channel.PendingPlacement
                ||pendingRecovery&&recovery is {WeiyangChannel:true,CommittedDungeonReturn:true}))
            return Result(LocalDungeonStatus.SelectorAcknowledged,run);
        var client110Special=channel is {Kind:LocalChannelKind.SpecialLobby,Ready:true,PendingPlacement:false,Position:{}} specialState
            &&LocalSpecialChannelRules.IsClient110(specialState.SpecialChannelId)?specialState:null;
        bool client110LobbyReady=account.Phase==LocalEntryPhase.Selected&&client110Special is not null;
        if(account.Phase != LocalEntryPhase.TownReady&&!current&&!client110LobbyReady)return Result(LocalDungeonStatus.Rejected,run,reason:"Character is not ready in town");
        if(!directMoveReplace&&pendingRecovery)
            return Result(LocalDungeonStatus.Rejected,run,reason:"Awaiting the native town-position confirmation");
        switch(command)
        {
            case LocalDungeonSceneControlCommand control:
                // kind0: 原生普通场景同步；kind1: 原生角色/演出场景分支（黑鸦、红玉、痛苦地下室、剧情图等）；
                // kind2/kind3: 110CN 剧情地图演出控制（DNF.exe 0x3fb54f6..0x3fb5517 实证 kind=2 与 kind=3 共用分支，如第二脊椎长脚罗特斯/天空之城下层）。
                // 均只做外观同步回显，不推进加载/房间清空/任务收据/持久数据。
                if(!loading||run.Scene is null||run.Death is not null||control.State>1
                    ||control.Kind is not (0 or 1 or 3)&&!(control.Kind==2&&run.Definition is {Client110RelaxedStory:true}))
                    return Result(LocalDungeonStatus.Rejected,run,reason:"No current scene or unsupported scene control");
                return new("LocalDungeon",new LocalDungeonOutcome(LocalDungeonStatus.SceneControl,account,run)
                    {SceneControlState=control.State,SceneControlKind=control.Kind});
            case LocalOperationHopeSelectCommand:
                if(loading||account.Phase!=LocalEntryPhase.TownReady||towns.DungeonGate(character.Town,character.Area)!=LocalOperationHopeLayout.Gate
                    ||!catalog.AvailableForCharacter(LocalOperationHopeLayout.Gate,character).Contains(LocalOperationHopeLayout.Dungeon))
                    return Result(LocalDungeonStatus.Rejected,run,reason:"Operation Hope is unavailable at this entrance");
                return Result(LocalDungeonStatus.OperationHopeSelected,run);
            case LocalDungeonSelectCommand select:
                if(loading&&run.DungeonCleared&&LocalRubyCurse.Supported(run.Definition!.Id)&&assetsStore is not null)
                {
                    var rubyAssets=await ReadAssets();
                    try{_=LocalRubyCurse.RequireClear(account,rubyAssets,run);_=LocalRubyCurse.Next(rubyAssets,select.Target==0?9700:select.Target,DateTimeOffset.UtcNow);}
                    catch(InvalidDataException error){return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                    return Result(LocalDungeonStatus.SelectorAcknowledged,run);
                }
                // A native retry of the selector can follow committed admission.
                // C16 remains responsible for validating all entry replay options.
                if(select is {Client110Native:true,DirectMoveReplaceActive:false,Target:>0}
                    &&current&&run is {Phase:LocalDungeonPhase.Loading,Definition:{} replayDefinition}
                    &&run.RunId!=Guid.Empty&&select.Target==(run.RequestedDungeon==0?replayDefinition.Id:run.RequestedDungeon))
                    return Result(LocalDungeonStatus.SelectorAcknowledged,run);
                if(loading&&!select.DirectMoveReplaceActive)return Result(LocalDungeonStatus.Rejected,run,reason:"A run is already active");
                int? nativeTownGate=towns.DungeonGate(character.Town,character.Area);
                int? gate=client110Special is {Position:{} specialPoint}
                    ?LocalSpecialChannelRules.Client110ResolvedDungeonGate(client110Special.SpecialChannelId,towns.DungeonGate(specialPoint.Town,specialPoint.Area))
                    :((select.Target!=0?LocalSpecialChannelRules.Client110AdvancedDungeonGateByDungeon(select.Target,nativeTownGate):null)
                        ??nativeTownGate
                        ??LocalSpecialChannelRules.Client110AdvancedDungeonGateByTownArea(character.Town,character.Area));
                if(gate is null)return Result(LocalDungeonStatus.Rejected,run,reason:"Current area is not a supported dungeon gate");
                if(gate==LocalGuildDungeonRules.Gate&&guildCatalog is {SupportsConquest:false})
                    return Result(LocalDungeonStatus.Rejected,run,reason:LocalGuildDungeonRules.UnavailableConquest);
                var permissions=catalog.AvailableForCharacter(gate.Value,character);
                if(gate==LocalGuildDungeonRules.Gate)
                {
                    if(guildStore is null||guildCatalog is null)return Result(LocalDungeonStatus.Rejected,run,reason:"Guild dungeon persistent owner is unavailable");
                    try
                    {
                        var guild=await guildStore.ReadGuildDungeonAsync(account,token);
                        LocalGuildGrowthRules.RequireMember(account,guild.Guild,guild.Progress);
                        permissions=permissions.Where(id=>LocalGuildDungeonRules.Open(guildCatalog.Resources,guild.Progress.DungeonGauges,id)).ToImmutableArray();
                    }
                    catch(InvalidDataException error){return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                }
                if(select.Target!=0 && !permissions.Contains(select.Target))
                    return Unavailable(select.Target,"Target is not permitted by this gate and level");
                // The native target handshake continues directly to entry. Reopening
                // NOTI27 resets that prepared scene; retain only the existing grant.
                if(select.Target!=0 && current && run.Phase==LocalDungeonPhase.Selecting
                    && run.Gate==gate.Value && run.Permissions.Contains(select.Target))
                    return select.Target==LocalWisdomRules.Dungeon
                        ?await Selector(LocalDungeonStatus.SelectorAcknowledged,run,select.Target)
                        :Result(LocalDungeonStatus.SelectorAcknowledged,run);
                var exitSettlement=context.Snapshot.Get<LocalDungeonSettlementState>();
                bool nextTaskQuickSelect=run.Phase==LocalDungeonPhase.Idle
                    &&exitSettlement is {ExitOption:1,WeiyangReservedReturn:false,ExitDifficulty:>0}
                    &&exitSettlement.Exited(account,run)
                    &&exitSettlement.ConsumeNextTaskConfirmed();
                var selector=new LocalDungeonState(context.SessionId,account.Epoch,character.Id,LocalDungeonPhase.Selecting,gate.Value,permissions)
                    {
                        Client110SpecialLobbyEntry=client110LobbyReady,
                        NextTaskPreferredDifficulty=nextTaskQuickSelect?exitSettlement!.ExitDifficulty:null,
                        NextTaskTargetDungeon=nextTaskQuickSelect?select.Target:0
                    };
                if(gate==LocalRubyCurse.Gate&&assetsStore is not null)
                {
                    var rubyView=await ReadAssets();
                    var treasury=LocalRubyTreasure.Read(rubyView,DateTimeOffset.UtcNow);
                    selector=selector with {RubyViewWeek=treasury.Week,RubyTreasureView=treasury};
                    return new("LocalDungeon",new LocalDungeonOutcome(LocalDungeonStatus.SelectorOpened,account,selector,true){Assets=rubyView});
                }
                return await Selector(LocalDungeonStatus.SelectorOpened,selector,select.Target,true);
            case LocalDungeonEnterCommand enter:
                if(!current)
                    return Unavailable(enter.Dungeon,"No current selector owner or active run");
                if(!enter.NormalOptions&&!enter.TrainingOptions)
                    return Unavailable(enter.Dungeon,"Unsupported dungeon enter options");
                // Translate guide aliases only. Standalone definitions retain their own
                // difficulty contract. The guide catalog rejects invalid child/difficulty pairs.
                uint selectedDungeon=Client110StormGuide.Resolve(enter.Dungeon,enter.Difficulty)??enter.Dungeon;
                if(!run.Permissions.Contains(enter.Dungeon)||!run.Permissions.Contains(selectedDungeon))
                    return Unavailable(enter.Dungeon,$"No current selector permission for dungeon {enter.Dungeon} at gate {run.Gate}");
                bool gaeBolgFloorMove=loading&&run.Gate==355&&enter.DirectMoveReplaceActive
                    &&enter.Dungeon is >=100003323u and <=100003325u;
                if(gaeBolgFloorMove&&(enter.ExpectedPriorRun is null||planningIdentity is null&&enter.SharedIdentity is null
                    ||LocalGaeBolgFloorTransition.NextDungeon(run)!=enter.Dungeon))
                    return Result(LocalDungeonStatus.Rejected,run,reason:"The current GaeBolg elevator is not cleared for this floor move");
                if(LocalFarmingDungeonRules.Challenge(enter.Dungeon)
                    && !LocalFarmingDungeonRules.ChallengeFameEligible(character,LocalCollectBoxRules.Fame(account,collectBoxes,DateTimeOffset.UtcNow)))
                    return Result(LocalDungeonStatus.Rejected,run,
                        reason:$"Challenge requires fame {LocalFarmingDungeonRules.ChallengeFameRequirement}",
                        rejection:LocalDungeonRejection.ChallengeFameUnavailable);
                bool rubyContinue=loading&&run.DungeonCleared&&LocalRubyCurse.Supported(run.Definition?.Id??0)
                    &&LocalRubyCurse.Supported(enter.Dungeon);
                if(loading&&!rubyContinue&&!enter.DirectMoveReplaceActive)
                {
                    bool conflicting=run.Phase!=LocalDungeonPhase.Loading
                        ||(run.RequestedDungeon==0?run.Definition?.Id:run.RequestedDungeon)!=enter.Dungeon
                        ||(run.Definition?.Difficulty!=enter.Difficulty&&run.NextTaskOriginalDifficulty!=enter.Difficulty)
                        ||run.Definition?.ChallengeStage!=enter.ChallengeStage||run.RequestedClassicHell!=enter.ClassicHellRequested;
                    if(conflicting)
                        return Result(LocalDungeonStatus.Rejected,run,reason:"Conflicting entry during an active run");
                    if(enter.Dungeon==LocalOperationHopeLayout.Dungeon&&character.Gameplay.OperationHopeEntries?.LastRun!=run.RunId)
                        return Result(LocalDungeonStatus.Rejected,run,reason:"Operation Hope admission was not committed for this run");
                    if(LocalGuildDungeonRules.Supported(enter.Dungeon))
                    {
                        if(guildStore is null||guildCatalog is null)return Result(LocalDungeonStatus.Rejected,run,reason:"Guild dungeon persistent owner is unavailable");
                        try
                        {
                            var guild=await guildStore.ReadGuildDungeonAsync(account,token);
                            LocalGuildGrowthRules.RequireMember(account,guild.Guild,guild.Progress);
                            if(LocalGuildDungeonProgressRules.ReadEntry(account,await ReadAssets(),run,guildCatalog.Resources).Request!=enter)
                                return Result(LocalDungeonStatus.Rejected,run,reason:"Guild entry replay changed its full native request");
                        }
                        catch(InvalidDataException error){return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                    }
                    if(enter.Dungeon==LocalWisdomRules.Dungeon&&assetsStore is not null)
                    {
                        try{LocalWisdomRules.RequireEntry(await ReadAssets(),run);}
                        catch(Exception error) when(error is InvalidDataException or JsonException)
                        {return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                    }
                    if(LocalWatcherRules.Supported(enter.Dungeon)&&assetsStore is not null)
                    {
                        try{LocalWatcherRules.RequireEntry(await ReadAssets(),run);}
                        catch(Exception error) when(error is InvalidDataException or JsonException)
                        {return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                    }
                    if(LocalStormLaneRules.Supported(enter.Dungeon)&&assetsStore is not null)
                    {
                        try{LocalStormLaneRules.RequireEntry(await ReadAssets(),run);}
                        catch(InvalidDataException error){return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                    }
                    if(LocalRubyCurse.Supported(enter.Dungeon)&&assetsStore is not null)
                    {
                        try{LocalRubyCurse.RequireEntry(await ReadAssets(),run);}
                        catch(InvalidDataException error){return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                    }
                    if(LocalAbaddonRules.Supported(enter.Dungeon)&&assetsStore is not null)
                    {
                        try{LocalAbaddonRules.RequireEntry(await ReadAssets(),run);}
                        catch(InvalidDataException error){return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                    }
                    return Result(LocalDungeonStatus.EntryReplay,run);
                }
                int? enterNativeTownGate=towns.DungeonGate(character.Town,character.Area);
                int? currentGate=run.Client110SpecialLobbyEntry
                    ?(client110Special is {Position:{} enterPoint}
                        ?LocalSpecialChannelRules.Client110ResolvedDungeonGate(client110Special.SpecialChannelId,towns.DungeonGate(enterPoint.Town,enterPoint.Area))
                        :null)
                    :(LocalSpecialChannelRules.Client110AdvancedDungeonGateByDungeon(enter.Dungeon,enterNativeTownGate)
                        ??enterNativeTownGate
                        ??LocalSpecialChannelRules.Client110AdvancedDungeonGateByTownArea(character.Town,character.Area));
                if(run.Gate!=LocalTutorialRules.Gate && currentGate!=run.Gate)
                    return Result(LocalDungeonStatus.Rejected,run,reason:"The current entrance or quest qualification changed after selection");
                var available=catalog.AvailableForCharacter(run.Gate,character);
                if(!available.Contains(enter.Dungeon)||!available.Contains(selectedDungeon))
                    return Result(LocalDungeonStatus.Rejected,run,reason:"The current entrance or quest qualification changed after selection");
                uint hint=enter.QuestHint==uint.MaxValue?0:enter.QuestHint;
                var eligible=quests is null?ImmutableArray<ushort>.Empty:character.Gameplay.Quests.Active.Keys
                    .Where(id=>character.Gameplay.Quests.Cleared.GetValueOrDefault(id)==0
                        &&quests.Get(id) is {} quest&&catalog.IsQuestDestination(run.Gate,enter.Dungeon,quest)
                        &&LocalQuestsRules.IsCurrentDungeonCandidate(character,quest,quests)).Order().ToImmutableArray();
                if(hint>ushort.MaxValue)
                    return Result(LocalDungeonStatus.Rejected,run,reason:"The quest hint exceeds the supported quest identity range");
                // The native ordinary-entry writer infers this preference from
                // its local quest objects, which may include an unaccepted or
                // stale task. Only server-qualified tasks may select a maze;
                // an unrelated preference must not block ordinary entry.
                if(hint!=0&&!eligible.Contains((ushort)hint))hint=0;
                LocalDungeonDefinition? definition;
                var effectiveIdentity=planningIdentity??enter.SharedIdentity;
                uint seed=effectiveIdentity?.Seed??BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4));
                LocalAssetsSnapshot? stormAssets=null;
                LocalAssetsSnapshot? rubyAssetsEntry=null;
                if(LocalRubyCurse.Supported(enter.Dungeon))
                {
                    if(assetsStore is null||run.Gate!=LocalRubyCurse.Gate||!LocalRubyCurse.Allowed(character)||enter.Difficulty!=2)
                        return Result(LocalDungeonStatus.Rejected,run,reason:"Ruby requires its qualified durable fixed-difficulty entrance");
                    rubyAssetsEntry=await ReadAssets();
                    try
                    {
                        if(rubyContinue)_=LocalRubyCurse.RequireClear(account,rubyAssetsEntry,run);
                        selectedDungeon=LocalRubyCurse.Next(rubyAssetsEntry,enter.Dungeon,DateTimeOffset.UtcNow);
                    }
                    catch(InvalidDataException error){return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                }
                bool isClient110Rules=quests?.TolerateCrossVersionActive==true||client110Fame is not null||run.Gate==LocalStormLaneRules.Client110Gate;
                if(LocalStormLaneRules.Supported(enter.Dungeon))
                {
                    if(assetsStore is null||!LocalStormLaneRules.SupportedGate(run.Gate)||!LocalStormLaneRules.Allowed(character,isClient110Rules)||enter.Difficulty!=4)
                        return Result(LocalDungeonStatus.Rejected,run,reason:"Storm Lane requires its qualified durable fixed-difficulty entrance");
                    stormAssets=await ReadAssets();
                    try
                    {
                        var permitted=catalog.AvailableForCharacter(run.Gate,character).Where(run.Permissions.Contains).ToImmutableArray();
                        selectedDungeon=effectiveIdentity?.StormLaneRoute is {} sharedRoute
                            ?permitted.Contains(sharedRoute)&&!LocalStormLaneRules.Recent(stormAssets).Contains(sharedRoute)
                                ?sharedRoute:throw new InvalidDataException("Storm Lane shared route is no longer qualified")
                            :LocalStormLaneRules.Choose(permitted,stormAssets,seed);
                    }
                    catch(Exception error) when(error is InvalidDataException or JsonException)
                    {return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                }
                var resourceCharacter=run.Gate==LocalGuildDungeonRules.Gate&&effectiveIdentity?.GuildMonsterLevel is {} guildLevel?character with{Level=guildLevel}:character;
                var wisdomAdmissionAt=DateTimeOffset.UtcNow;
                bool wisdomSolo=effectiveIdentity is null&&run.PartyMemberCount==1&&run.SharedPartyGeneration==Guid.Empty;
                bool wisdomPotion=false;
                byte effectiveDifficulty=enter.Difficulty;
                bool inheritedDifficultyApplied=false;
                bool inheritNextTaskDifficulty=enter.Difficulty==0
                    &&effectiveIdentity?.PartyDifficultyResolved!=true
                    &&enter.ChallengeStage==0
                    &&run.Phase==LocalDungeonPhase.Selecting
                    &&run.NextTaskPreferredDifficulty is >0
                    &&(run.NextTaskTargetDungeon==0||run.NextTaskTargetDungeon==enter.Dungeon)
                    &&!LocalRubyCurse.Supported(enter.Dungeon)
                    &&!LocalStormLaneRules.Supported(enter.Dungeon)
                    &&!(LocalWisdomRules.SupportedGate(run.Gate)&&selectedDungeon==LocalWisdomRules.Dungeon);
                try
                {
                    wisdomPotion=selectedDungeon==LocalWisdomRules.Dungeon&&wisdomSolo
                        &&LocalWisdomBuffPotionRules.Remaining(character.Gameplay,wisdomAdmissionAt.ToUnixTimeSeconds())!=0;
                    if(effectiveIdentity is not null&&LocalWisdomRules.SupportedGate(run.Gate)&&selectedDungeon==LocalWisdomRules.Dungeon)
                        definition=enter.ChallengeStage==0?catalog.GetPartyWisdomForCharacter(run.Gate,character,enter.Difficulty,seed):null;
                    else if(wisdomPotion&&LocalWisdomRules.SupportedGate(run.Gate))
                        definition=enter.ChallengeStage==0?catalog.GetWisdomForCharacter(run.Gate,character,enter.Difficulty,seed,true):null;
                    else
                    {
                        definition=null;
                        if(inheritNextTaskDifficulty)
                        {
                            uint? cachedFame=null;
                            for(int candidate=run.NextTaskPreferredDifficulty!.Value;candidate>=1;candidate--)
                            {
                                byte candidateDifficulty=(byte)candidate;
                                var candidateDef=catalog.GetForCharacter(run.Gate,selectedDungeon,resourceCharacter,hint,eligible,candidateDifficulty,seed,enter.ChallengeStage,enter.MistAnomalyActive);
                                if(candidateDef is null)continue;
                                if(candidateDef.SelectEnterDifficulty(hint,candidateDifficulty) is not {} resolvedCandidate)continue;
                                if(!LocalDungeonDifficultyRules.CanEnterDifficulty(character,resolvedCandidate.Id,resolvedCandidate.Difficulty,out _))continue;
                                if(!resolvedCandidate.Client110FameByDifficulty.IsDefaultOrEmpty
                                    &&resolvedCandidate.Difficulty<resolvedCandidate.Client110FameByDifficulty.Length
                                    &&resolvedCandidate.Client110FameByDifficulty[resolvedCandidate.Difficulty] is >0 and uint candidateRequiredFame)
                                {
                                    if(client110Fame is null)continue;
                                    if(cachedFame is null)
                                    {
                                        var fameAssets=assetsStore is null?receiptCandidate:await ReadAssets();
                                        cachedFame=client110Fame(account,character,fameAssets);
                                    }
                                    if(cachedFame.Value<candidateRequiredFame)continue;
                                }
                                definition=resolvedCandidate;
                                effectiveDifficulty=candidateDifficulty;
                                inheritedDifficultyApplied=true;
                                break;
                            }
                        }
                        definition??=catalog.GetForCharacter(run.Gate,selectedDungeon,resourceCharacter,hint,eligible,enter.Difficulty,seed,enter.ChallengeStage,enter.MistAnomalyActive);
                    }
                }
                catch(InvalidDataException ex){return Result(LocalDungeonStatus.Rejected,run,reason:ex.Message);}
                if(definition is null)return Result(LocalDungeonStatus.Rejected,run,reason:"No ordinary PVF maze is available");
                if(definition.Id==LocalOperationHopeLayout.Dungeon&&(assetsStore is null||definition.OperationHopeQuota is null||!clientDelegatedCombat))
                    return Result(LocalDungeonStatus.Rejected,run,reason:"Operation Hope requires durable admission, combat and its PVF quota");
                if(LocalGuildDungeonRules.Supported(definition.Id)&&assetsStore is null)
                    return Result(LocalDungeonStatus.Rejected,run,reason:"Guild dungeon requires its durable admission transaction");
                if(definition.Id==LocalWisdomRules.Dungeon&&assetsStore is null)
                    return Result(LocalDungeonStatus.Rejected,run,reason:"Wisdom requires the durable ticket and fatigue transaction");
                if(LocalAbaddonRules.Supported(enter.Dungeon)
                    &&(assetsStore is null||!definition.Abaddon||!LocalAbaddonRules.Allowed(character,enter.Dungeon,isClient110Rules)))
                    return Result(LocalDungeonStatus.Rejected,run,reason:"Abaddon requires its durable qualified solo entrance");
                if(definition.SelectEnterDifficulty(hint,effectiveDifficulty) is not {} difficultyDefinition)
                    return Result(LocalDungeonStatus.Rejected,run,reason:"Requested difficulty differs from the frozen PVF dungeon");
                definition=difficultyDefinition;
                if(definition.HarlemHell is not null)
                    definition=LocalHarlemHellRules.ApplyEntry(definition,enter.HellMode,seed);
                if(definition.SuddenMissionConfig is not null)
                    definition=LocalSuddenDungeonMissionRules.ApplyEntry(definition,seed);
                if(!LocalDungeonDifficultyRules.CanEnterDifficulty(character,definition.Id,definition.Difficulty,out string? difficultyLockReason))
                    return new("LocalDungeon",new LocalDungeonOutcome(LocalDungeonStatus.Rejected,account,run,
                        Reason:difficultyLockReason)
                        {Rejection=LocalDungeonRejection.Client110DifficultyLocked});
                if(!definition.Client110FameByDifficulty.IsDefaultOrEmpty
                    && definition.Difficulty < definition.Client110FameByDifficulty.Length
                    && definition.Client110FameByDifficulty[definition.Difficulty] is >0 and uint requiredFame)
                {
                    var fameAssets=assetsStore is null?receiptCandidate:await ReadAssets();
                    if(client110Fame is null||client110Fame(account,character,fameAssets)<requiredFame)
                        return new("LocalDungeon",new LocalDungeonOutcome(LocalDungeonStatus.Rejected,account,run,
                            Reason:$"Dungeon difficulty requires adventurer fame {requiredFame}")
                            {Rejection=LocalDungeonRejection.Client110FameUnavailable,RequiredFame=requiredFame});
                }
                if(enter.StartRoomOverride is var (overrideX,overrideY)
                    &&definition.Rooms.FirstOrDefault(r=>r.X==overrideX&&r.Y==overrideY) is {} overrideStart
                    &&(enter.AllowUnreachableStartRoom
                        ||LocalDungeonNavigation.CanReachBossByGates(definition,overrideStart)
                        ||!LocalDungeonNavigation.CanReachBossByGates(definition,definition.Start)))
                {
                    definition=definition with {Start=overrideStart};
                }
                if(enter.ReplaceBossCode is >0 and var bossCode)
                {
                    var replacedRooms=definition.Rooms.Select(r=>r.X==definition.BossX&&r.Y==definition.BossY
                        ?r with {Monsters=r.Monsters.Select(m=>m.Type==3&&m.BlocksRoom&&!m.Dummy?m with {Code=bossCode}:m).ToImmutableArray()}
                        :r).ToImmutableArray();
                    var replacedStart=replacedRooms.FirstOrDefault(r=>r.X==definition.Start.X&&r.Y==definition.Start.Y)??definition.Start;
                    definition=definition with {Start=replacedStart,Rooms=replacedRooms};
                }
                if(enter.RoomMapIdOverrides is { Count: > 0 } mapOverrides)
                {
                    var overriddenRooms=definition.Rooms.Select(r=>mapOverrides.TryGetValue((r.X,r.Y),out uint overrideMapId)&&overrideMapId>0
                        ?r with {MapId=overrideMapId}
                        :r).ToImmutableArray();
                    var overriddenStart=overriddenRooms.FirstOrDefault(r=>r.X==definition.Start.X&&r.Y==definition.Start.Y)??definition.Start;
                    definition=definition with {Start=overriddenStart,Rooms=overriddenRooms};
                }
                if(enter.ExtraMonstersByMapId is { Count: > 0 } extraByMap)
                {
                    var updatedRooms=definition.Rooms.Select(r=>extraByMap.TryGetValue(r.MapId,out var extra)&&!extra.IsDefaultOrEmpty
                        ?r with {Monsters=r.Monsters.AddRange(extra)}:r).ToImmutableArray();
                    var updatedStart=updatedRooms.FirstOrDefault(r=>r.X==definition.Start.X&&r.Y==definition.Start.Y)
                        ??(extraByMap.TryGetValue(definition.Start.MapId,out var startExtra)&&!startExtra.IsDefaultOrEmpty
                            ?definition.Start with {Monsters=definition.Start.Monsters.AddRange(startExtra)}:definition.Start);
                    definition=definition with {Start=updatedStart,Rooms=updatedRooms};
                }
                var watcherAdmissionAt=DateTimeOffset.UtcNow;
                bool prionSolo=effectiveIdentity is null&&run.PartyMemberCount==1&&run.SharedPartyGeneration==Guid.Empty;
                if(definition.Watcher is {} watcherSource)
                {
                    if(assetsStore is null||watcherEquipment is null||!clientDelegatedCombat)
                        return Result(LocalDungeonStatus.Rejected,run,reason:"Watcher requires prepared rewards and the durable admission owner");
                    try
                    {
                        bool prionBoost=!watcherSource.EndGuide&&prionSolo
                            &&LocalPrionPotionRules.Remaining(character.Gameplay,watcherAdmissionAt.ToUnixTimeSeconds())!=0;
                        var watcherPlan=watcherEquipment.Plan(watcherSource,seed,prionBoost);
                        if(watcherPlan.PrionBoost!=prionBoost)throw new InvalidDataException("Watcher catalog omitted the frozen Prion potion effect");
                        if(watcherPlan.Hash!=watcherEquipment.SourceHash(watcherSource))throw new InvalidDataException("Watcher plan lacks its injected prepared equipment identity");
                        definition=LocalWatcherRules.Freeze(definition,watcherPlan);
                    }
                    catch(InvalidDataException error){return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                }
                if(enter.ChallengeStage!=definition.ChallengeStage)return Result(LocalDungeonStatus.Rejected,run,reason:"Requested challenge stage differs from the frozen PVF dungeon");
                if(definition.Id!=selectedDungeon||!definition.QuestConnections.IsEmpty&&!definition.QuestConnections.Any(eligible.Contains))
                    return Result(LocalDungeonStatus.Rejected,run,reason:"The selected maze has no current accepted quest qualification");
                if(definition.Tournament is not null)
                {
                    try{definition=LocalTournamentRules.Freeze(definition,seed);}
                    catch(InvalidDataException ex){return Result(LocalDungeonStatus.Rejected,run,reason:ex.Message);}
                }
                try { definition=LocalClassicHellRules.PrepareForEntry(catalog,run.Gate,definition,seed,enter.ClassicHellRequested,assetsStore is not null); }
                catch(InvalidDataException ex){return Result(LocalDungeonStatus.Rejected,run,reason:ex.Message);}
                (ushort First,LocalDungeonActorSpace Next) allocation;
                try
                {
                    int alignModulus=effectiveIdentity is null&&enter.ActorFirstAlignModulus>1?enter.ActorFirstAlignModulus:1;
                    int alignRemainder=0;
                    if(alignModulus>1)
                    {
                        int bossOffset=LocalDungeonNavigation.TryPrimaryBossActorOffset(definition,out int detectedOffset)?detectedOffset:0;
                        alignRemainder=enter.ActorFirstAlignRemainder-bossOffset;
                    }
                    allocation=(effectiveIdentity is {} shared
                        ?new LocalDungeonActorSpace(context.SessionId,shared.ActorFirst)
                        :context.Snapshot.Get<LocalDungeonActorSpace>()??new(context.SessionId)).Reserve(context.SessionId,definition,alignModulus:alignModulus,alignRemainder:alignRemainder);
                }
                catch(InvalidDataException ex){return Result(LocalDungeonStatus.Rejected,run,reason:ex.Message);}
                // The hint chooses among server-qualified resource branches;
                // it never creates acceptance or bypasses selector permission.
                var destinationState=gaeBolgFloorMove
                    ?new LocalDungeonState(run.Owner,run.Epoch,run.CharacterId,LocalDungeonPhase.Selecting,run.Gate,run.Permissions)
                    {
                        Client110SpecialLobbyEntry=run.Client110SpecialLobbyEntry,
                        SharedPartyGeneration=run.SharedPartyGeneration,PartyMemberCount=run.PartyMemberCount,
                        PartyCombatMembers=run.PartyCombatMembers,PartyCombatSlots=run.PartyCombatSlots
                    }
                    :run;
                var started=destinationState with {Phase=LocalDungeonPhase.Loading,Definition=definition,RunId=effectiveIdentity?.RunId??Guid.NewGuid(),Damage=null,ActorFirst=allocation.First,
                    DuskyOperation=enter.DuskyOperation,
                    RewardLevel=character.Level,StartedAtTimestamp=effectiveIdentity?.StartedAtTimestamp??Stopwatch.GetTimestamp(),DeadActors=ImmutableHashSet<ushort>.Empty,
                    DeadPassiveObjects=ImmutableHashSet<(byte,byte,uint)>.Empty,
                    ClearedRooms=ImmutableHashSet<(byte,byte)>.Empty,DungeonCleared=false,ClearElapsedMilliseconds=0,MonsterExperienceTotals=[0,0,0,0],
                    Room=definition.Start,Visited=ImmutableHashSet.Create((definition.Start.X,definition.Start.Y)),InitializedRooms=ImmutableHashSet<(byte,byte)>.Empty,
                    InCinematicLayer=false,TransitionMode=0,LastLayerSequence=null,PendingWisdomLayer=null,InitializedLayers=ImmutableHashSet<(byte,byte)>.Empty,
                    Seed=seed,RequestedDungeon=enter.Dungeon,RequestedClassicHell=enter.ClassicHellRequested,NextTaskPreferredDifficulty=null,NextTaskTargetDungeon=0,
                    NextTaskOriginalDifficulty=inheritedDifficultyApplied?enter.Difficulty:null,
                    VillageElevator=null,StormWrathWeek=0,RubyEntry=null,AbaddonEntry=null,AbaddonClock=null,AbaddonSymbols=0,WeiyangEntry=null,
                    WeiyangAltarObservations=ImmutableDictionary<ushort,LocalWeiyangAltarObservation>.Empty,DisableCheckpoint=disableOrdinaryCheckpoints};
                if(rubyAssetsEntry is not null)started=started with {RubyEntry=LocalRubyCurse.CreateEntry(rubyAssetsEntry,started)};
                bool weeklyStorm=LocalStormWrathWeeklyRules.Supports(definition.Id);
                if(weeklyStorm&&assetsStore is null)
                    return Result(LocalDungeonStatus.Rejected,run,reason:"Storm's Wrath requires its persisted weekly bindings");
                if(assetsStore is not null)
                {
                    if(!character.Gameplay.Initialized || character.Gameplay.Progression.Hp==0)return Result(LocalDungeonStatus.Rejected,run,reason:"Player profile is unavailable or dead");
                    LocalAssetsSnapshot? abaddonAssets=null;
                    if(definition.Abaddon)
                    {
                        abaddonAssets=await ReadAssets();
                        var history=await assetsStore.ReadAbaddonHistoryAsync(account,token);
                        try{started=started with {AbaddonEntry=LocalAbaddonRules.Plan(account,abaddonAssets,started,history,DateTimeOffset.UtcNow)};}
                        catch(InvalidDataException error){return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                    }
                    LocalProgressionState progress;
                    var admissionTime=effectiveIdentity?.AdmissionTime??DateTimeOffset.UtcNow;
                    ushort? weeklyStormCost=null;
                    if(weeklyStorm)
                    {
                        try
                        {
                            var weekly=LocalStormWrathWeeklyRules.Admission(account,admissionTime);
                            started=started with {StormWrathWeek=weekly.Week};
                            weeklyStormCost=weekly.Cost;
                        }
                        catch(InvalidDataException error){return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                    }
                    var assets=abaddonAssets??rubyAssetsEntry??stormAssets??refreshedAssets??context.Snapshot.Get<LocalAssetsSnapshot>();
                    if(assets is null||!assets.Current(account))assets=await ReadAssets();
                    ImmutableArray<LocalAssetDebit> plannedMaterialDebits=[];
                    bool materialFreeFatigue=false;
                    try
                    {
                        progress=character.Gameplay.Progression;
                        if(definition.Tournament is null)
                        {
                            progress=LocalProgressionRules.RefreshFatigue(progress,admissionTime);
                            ushort cost=weeklyStormCost??started.AbaddonEntry?.Fatigue??definition.EntryFatigueCost;
                            bool fatigueAvailable=cost==0||progress.Fatigue>0;
                            if(definition.RunEntryCost is {} preMatCost)
                            {
                                if(!preMatCost.TryPlanAdmission(assets,admissionTime,fatigueAvailable,out plannedMaterialDebits,out materialFreeFatigue,out _))
                                {
                                    if(!fatigueAvailable)
                                        return Result(LocalDungeonStatus.Rejected,run,
                                            reason:"No fatigue available for a new dungeon",rejection:LocalDungeonRejection.FatigueUnavailable);
                                    return new("LocalDungeon",new LocalDungeonOutcome(LocalDungeonStatus.Rejected,account,run,
                                        Reason:$"Not enough {preMatCost.MaterialName} for {preMatCost.DungeonName} entry")
                                        {Rejection=LocalDungeonRejection.WisdomTicketUnavailable,RequiredEntryTickets=preMatCost.MaterialCount,
                                            EntryCostMessage=preMatCost.ShortageMessage()});
                                }
                                if(materialFreeFatigue)cost=0;
                            }
                            if(cost!=0&&progress.Fatigue==0||definition.OperationHope is {} hope&&progress.Fatigue<hope.MinimumFatigue)return Result(LocalDungeonStatus.Rejected,run,
                                reason:"No fatigue available for a new dungeon",rejection:LocalDungeonRejection.FatigueUnavailable);
                            progress=LocalProgressionRules.ChargeFatigue(progress,admissionTime,true,cost:cost,
                                luck:definition.AllowsOrdinaryMonsterDrops?luck:null);
                        }
                    }
                    catch(InvalidDataException ex){return Result(LocalDungeonStatus.Rejected,run,reason:ex.Message);}
                    var next=character with {Gameplay=character.Gameplay with {Progression=progress}};
                    if(definition.OperationHopeQuota is {} hopeQuota)
                    {
                        try
                        {
                            var admitted=LocalOperationHopeAdmission.TryEnter(next.Gameplay,hopeQuota,started.RunId,admissionTime);
                            if(admitted is null)return Result(LocalDungeonStatus.Rejected,run,reason:LocalOperationHopeAdmission.CountExhaustedNotice,
                                rejection:LocalDungeonRejection.OperationHopeCountUnavailable);
                            next=next with {Gameplay=admitted};
                        }
                        catch(InvalidDataException error){return Result(LocalDungeonStatus.Rejected,run,reason:error.Message,
                            rejection:LocalDungeonRejection.OperationHopeCountInvalid);}
                    }
                    LocalAssetsSnapshot nextAssets=weeklyStormCost is >0?LocalStormWrathWeeklyRules.Attach(assets,started):assets;
                    if(started.AbaddonEntry is {} abaddonAdmission)
                        nextAssets=LocalAssetMutations.PlanChange(account,assets,[],[],new(),
                            new(LocalAbaddonRules.EntryKey(started.RunId),JsonSerializer.Serialize(abaddonAdmission),"admitted"),next);
                    if(started.RubyEntry is not null)
                        nextAssets=LocalAssetMutations.PlanChange(account,assets,[],[],new(),
                            new(LocalRubyCurse.EntryKey(started.RunId),JsonSerializer.Serialize(started.RubyEntry),"admitted"),next);
                    if(stormAssets is not null)
                        nextAssets=LocalAssetMutations.PlanChange(account,assets,[],[],new(),
                            new(LocalStormLaneRules.EntryKey(started.RunId),JsonSerializer.Serialize(new LocalStormLaneEntryInput(
                                LocalStormLaneRules.Policy,character.Id,started.RunId,enter.Dungeon,definition.Id,seed,definition.ResourceHash)),"admitted"),next);
                    if(definition.RunEntryCost is {} matCost)
                    {
                        nextAssets=LocalAssetMutations.PlanChange(account,assets,plannedMaterialDebits,[],new(),
                            new($"material-entry:{started.RunId:N}",JsonSerializer.Serialize(new {definition.Id,matCost.MaterialItemId,matCost.MaterialCount,materialFreeFatigue}),"admitted"),next,debitTime:admissionTime);
                    }
                    if(definition.Id==LocalWisdomRules.Dungeon)
                    {
                        try
                        {
                            LocalWisdomRules.Validate(definition.WisdomReward??throw new InvalidDataException("Wisdom outcome is absent"));
                            if(!LocalWisdomRules.TryEntryDebitsAt(assets,definition.EntryTicketCount,definition.WisdomPasses,out var debits,definition.WisdomMaterials,definition.ExtraWisdomMaterialIds,admissionTime))
                                return new("LocalDungeon",new LocalDungeonOutcome(LocalDungeonStatus.Rejected,account,run,
                                    Reason:"Not enough time guide stones for Wisdom entry")
                                    {Rejection=LocalDungeonRejection.WisdomTicketUnavailable,RequiredEntryTickets=definition.EntryTicketCount});
                            var potion=LocalWisdomBuffPotionRules.Admit(next,definition.Id,wisdomSolo,wisdomAdmissionAt.ToUnixTimeSeconds(),
                                definition.WisdomReward!.Policy==LocalWisdomRules.PotionPolicy);
                            next=potion.Character;
                            string input=JsonSerializer.Serialize(new LocalWisdomEntryInput(definition.WisdomReward!.Policy,account.OwnerGuid,account.Epoch,character.Id,
                                started.RunId,definition.Id,definition.ResourceHash,definition.ResourceVariant,definition.Difficulty,definition.EntryTicketCount,
                                started.Seed,definition.WisdomReward,debits){Materials=definition.WisdomMaterials,Potion=potion.Debit});
                            nextAssets=LocalAssetMutations.PlanChange(account,assets,debits,[],new(),
                                new(LocalWisdomRules.EntryKey(started.RunId),input,"admitted"),next,debitTime:admissionTime);
                        }
                        catch(InvalidDataException error){return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                    }
                    if(definition.Watcher is {} watcher)
                    {
                        try
                        {
                            var admitted=watcherAdmissionAt;
                            var prion=LocalPrionPotionRules.Admit(next,definition.Id,prionSolo,admitted.ToUnixTimeSeconds(),definition.WatcherReward!.PrionBoost);
                            next=prion.Character;
                            int beforeGauge=LocalWatcherGaugeRules.Read(next.Gameplay);
                            LocalWatcherGaugeDebit? gauge=null;
                            if(watcher.EndGuide)
                            {
                                if(beforeGauge<watcher.RequiredGauge)return Result(LocalDungeonStatus.Rejected,run,
                                    reason:"终末的引导需要100000凝视之光。",rejection:LocalDungeonRejection.WatcherGaugeUnavailable);
                                gauge=new(beforeGauge,watcher.RequiredGauge,beforeGauge-watcher.RequiredGauge);
                                next=next with {Gameplay=next.Gameplay with {WatcherGauge=gauge.After}};
                            }
                            if(!LocalWatcherTicketRules.TrySelect(assets,watcher.Tickets,admitted,out var selectedTickets))
                                return Result(LocalDungeonStatus.Rejected,run,reason:$"{(watcher.EndGuide?"终末的引导":"裂缝注视者")}需要{watcher.Tickets.Count}个时间引导石或有效通行证。",
                                    rejection:LocalDungeonRejection.WatcherTicketUnavailable);
                            var input=new LocalWatcherEntryInput(watcher.EndGuide?LocalWatcherRules.EndGuidePolicy:LocalWatcherRules.Policy,account.OwnerGuid,account.Epoch,character.Id,
                                started.RunId,definition.Id,definition.ResourceHash,watcher.Hash,definition.MazeIndex,started.Seed,
                                admitted.ToUnixTimeSeconds(),definition.WatcherReward!,selectedTickets){Gauge=gauge,Prion=prion.Debit};
                            nextAssets=LocalAssetMutations.PlanChange(account,assets,selectedTickets.Debits,[],new(),
                                new(LocalWatcherRules.EntryKey(started.RunId),JsonSerializer.Serialize(input),"admitted"),next,debitTime:admitted);
                        }
                        catch(InvalidDataException error){return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                    }
                    LocalGuildDungeonEntryPlan? guildEntry=null;
                    if(LocalGuildDungeonRules.Supported(definition.Id))
                    {
                        if(guildStore is null||guildCatalog is null)return Result(LocalDungeonStatus.Rejected,run,reason:"Guild dungeon persistent owner is unavailable");
                        try
                        {
                            guildEntry=LocalGuildDungeonProgressRules.CreateEntry(account,await guildStore.ReadGuildDungeonAsync(account,token),guildCatalog.Resources,started,enter);
                            nextAssets=LocalReceiptChanges.Add(nextAssets,LocalGuildDungeonProgressRules.EntryReceipt(guildEntry));
                        }
                        catch(InvalidDataException error){return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                    }
                    started=LocalLostLandObjectDrops.SealRoom(started,started.Room??definition.Start,character.Id,itemTemplates);
                    next=LocalDungeonCheckpoint.Capture(next,started);
                    IPreparedLocalAssetsWrite write;
                    try
                    {
                        write=guildEntry is null?await assetsStore.PrepareGameplayChangeAsync(account,assets,next,nextAssets,token)
                            :await guildStore!.PrepareGuildDungeonEntryAsync(account,assets,next,nextAssets,guildEntry,token);
                    }
                    catch(LocalEntryPersistenceException){return Result(LocalDungeonStatus.Rejected,run,reason:"Entry preparation rolled back");}
                    catch(InvalidDataException error){return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                    try{LocalPreparedGameplayProof.Validate(write,account,assets,next,nextAssets);return new("LocalDungeon",Prepared:new EntryPrepared(write,started,LocalDungeonStatus.EntryStarted,account,assets,run,allocation.Next));}
                    catch(InvalidDataException error){write.Dispose();return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                    catch{write.Dispose();throw;}
                }
                started=LocalLostLandObjectDrops.SealRoom(started,started.Room??definition.Start,character.Id,itemTemplates);
                return Result(LocalDungeonStatus.EntryStarted,started,true,actorSpace:allocation.Next);
            case LocalDungeonMoveCommand move:
                if(move.ExpectedRoom is { } source && (run.Room is null || source!=(run.RunId,run.Room.X,run.Room.Y)))
                    return Result(LocalDungeonStatus.Rejected,run,reason:"Party move source room changed");
                if(!current||!loading||run.Death is not null&&(!move.PartyFollower||assetsStore is null
                    ||!(LocalGuildPartyDungeonCombatRules.DefeatedMember(account,await ReadAssets(),run)
                        ||run.Client110SpecialLobbyEntry&&LocalRevivalRules.HasCommittedPlayerDeath(await ReadAssets(),run))))
                    return Result(LocalDungeonStatus.Rejected,run,reason:"No living player or defeated party follower in the current room");
                if(LocalAbaddonMechanicsRules.Failed(run))return Result(LocalDungeonStatus.Rejected,run,reason:"Abaddon attempt has failed");
                if(run.Definition?.Tournament is not null)return Result(LocalDungeonStatus.Rejected,run,reason:"Tournament rounds share one arena and do not use room movement");
                var room=run.Room??run.Definition!.Start;
                if(LocalWeiyangStory.Loaded(run)&&!run.DungeonCleared)
                    return Result(LocalDungeonStatus.Rejected,run,reason:"Weiyang final movie must finish before leaving its layer");
                if(move.Layer)
                {
                    if(!run.InCinematicLayer&&LocalWeiyangStory.Layer(run.Definition,room)
                        &&run.InitializedLayers.Contains((room.X,room.Y)))
                        return Result(LocalDungeonStatus.Rejected,run,reason:"Weiyang story terminal layer cannot reopen");
                    if(move.X!=room.X||move.Y!=room.Y||room.CinematicLayer is null||run.Phase!=LocalDungeonPhase.Ready
                        ||run.LastLayerSequence==move.Sequence||!run.InitializedRooms.Contains((room.X,room.Y))
                        ||!run.InCinematicLayer&&run.InitializedLayers.Contains((room.X,room.Y))
                            &&(run.Definition is {Id:100000197}||run.Definition is not {Client110RelaxedStory:true}&&run.Definition is not {Id:100000006 or >=100000326 or >=291100428 and <=291100460}))
                        return Result(LocalDungeonStatus.Rejected,run,reason:"No new qualified cinematic layer transition");
                    if(LocalWisdomStory.LotusMirrorSequence(run.Definition,room)||LocalWisdomStory.SolidarisBirdieSequence(run.Definition,room))
                    {
                        // 消灭长脚罗特斯 (Quest 3215, 53543) 与神界蓝调 (Quest 21234, 100009837) 三段式双层切换：
                        // 1) base -> interlude (InCinematicLayer=true, InCinematicInterlude=true, mode=1)
                        // 2) interlude -> final combat layer (InCinematicLayer=true, InCinematicInterlude=false, mode=1)
                        // 3) final combat layer -> base (InCinematicLayer=false, InCinematicInterlude=false, mode=2)
                        if(!run.InCinematicLayer)
                            return Result(LocalDungeonStatus.RoomStarted,run with {InCinematicLayer=true,
                                InCinematicInterlude=true,TransitionMode=1,LastLayerSequence=move.Sequence,
                                Phase=LocalDungeonPhase.Loading},true);
                        if(run.InCinematicInterlude)
                            return Result(LocalDungeonStatus.RoomStarted,run with {InCinematicLayer=true,
                                InCinematicInterlude=false,TransitionMode=1,LastLayerSequence=move.Sequence,
                                Phase=LocalDungeonPhase.Loading},true);
                        return Result(LocalDungeonStatus.RoomStarted,run with {InCinematicLayer=false,
                            InCinematicInterlude=false,TransitionMode=2,LastLayerSequence=move.Sequence,
                            Phase=LocalDungeonPhase.Loading},true);
                    }
                    bool oculusSequence=LocalWisdomStory.OculusSequence(run.Definition,room);
                    if((oculusSequence||LocalWisdomStory.OculusFinale(run.Definition,room))&&!LocalWisdomStory.OculusTerminalBound(room))
                        return Result(LocalDungeonStatus.Rejected,run,reason:"Oculus final cinematic source is not bound");
                    if(oculusSequence)
                    {
                        if(run.InCinematicLayer&&!run.InCinematicInterlude
                            ||room.CinematicEntry is not {MapId:100008528,Movie:14881,Hash.Length:64} proof
                            ||!proof.Hash.All(Uri.IsHexDigit))
                            return Result(LocalDungeonStatus.Rejected,run,reason:"No further qualified Oculus cinematic transition");
                        return Result(LocalDungeonStatus.RoomStarted,run with {InCinematicLayer=true,
                            InCinematicInterlude=!run.InCinematicInterlude,TransitionMode=1,LastLayerSequence=move.Sequence,
                            Phase=LocalDungeonPhase.Loading},true);
                    }
                    if(!run.InCinematicLayer&&LocalDungeonScriptTerminal.SharedAwakeningLayer(run.Definition,room)
                        &&!LocalDungeonScriptTerminal.AwakeningBattleEnded(run,room))
                        return Result(LocalDungeonStatus.Rejected,run,reason:"Awakening layer requires the three preceding APC deaths");
                    if(run.Definition?.Id==LocalAventusStory.Dungeon)
                    {
                        if(!LocalAventusStory.Layer(run.Definition,room)||LocalAventusStory.Returned(run)||assetsStore is null)
                            return Result(LocalDungeonStatus.Rejected,run,reason:"No new qualified Aventus battle transition");
                        if(!LocalAventusStory.BattleEnded(run))
                            return Result(LocalDungeonStatus.LayerDeferred,run with {PendingWisdomLayer=run.PendingWisdomLayer??move},
                                run.PendingWisdomLayer is null,reason:"Waiting for the current Aventus battle death");
                        try{LocalAventusStory.RequireBattleDeath(account,await ReadAssets(),run,LocalAventusStory.Room(run));}
                        catch(InvalidDataException error){return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                    }
                    if(!run.InCinematicLayer&&LocalWisdomStory.Layer(run.Definition,room)
                        &&(run.Definition is {Id:100000197}||!LocalDungeonCinematicClear.ScriptedEntry(room))
                        &&(run.Definition is {Id:100000197}||run.Definition is not {Client110RelaxedStory:true}||LocalWisdomStory.OculusFinale(run.Definition,room)))
                    {
                        if(assetsStore is null)return Result(LocalDungeonStatus.Rejected,run,reason:"Wisdom story layer requires its durable battle owner");
                        // Native C45 can precede the dying actor's C39. Retain
                        // one request in this run, without ACK or scene changes.
                        // The death projection drains it only after COMMIT.
                        bool wisdomIntroduction=run.Definition is {Id:100000197};
                        ushort battleActor=LocalDungeonNavigation.ActorBase(run);
                        if(!run.ClearedRooms.Contains((room.X,room.Y))||wisdomIntroduction&&!run.DeadActors.Contains(battleActor))
                            return Result(LocalDungeonStatus.LayerDeferred,run with {PendingWisdomLayer=run.PendingWisdomLayer??move},
                                run.PendingWisdomLayer is null,reason:"Waiting for the current Wisdom battle death");
                        try
                        {
                            var committed=await ReadAssets();
                            // 泛化的剧情切层既覆盖无阻塞基座房（ServerGeneratedEmptyRoom），
                            // 也覆盖首行为友方演出 NPC、真实战斗怪在后续下标的基座房，
                            // 统一按房间真实清房收据核验而非硬查 ActorBase[0]。
                            // 110CN mainline resources also set RelaxedStory. Quest12176
                            // still needs the real battle death, rather than a generic
                            // story-move clear, before its separate terminal is generated.
                            if(wisdomIntroduction)
                            {
                                var death=LocalDungeonCombatRules.ReadCommittedDeath(account,committed,run,room,battleActor);
                                if(!death.RoomCleared||death.DungeonCleared)
                                    throw new InvalidDataException("Wisdom story layer requires its committed base battle clear");
                            }
                            else LocalQuestsRules.RequireCommittedRoomClear(account,character,committed,run,room);
                        }
                        catch(InvalidDataException error){return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                    }
                    if(!run.InCinematicLayer&&(LocalStormLaneStory.Layer(run.Definition,room)||LocalSkyTowerOpeningStory.Layer(run.Definition,room)))
                    {
                        if(assetsStore is null)return Result(LocalDungeonStatus.Rejected,run,reason:"Story battle layer requires its durable battle owner");
                        if(!run.ClearedRooms.Contains((room.X,room.Y)))
                            return Result(LocalDungeonStatus.LayerDeferred,run with {PendingWisdomLayer=run.PendingWisdomLayer??move},
                                run.PendingWisdomLayer is null,reason:"Waiting for the current story base battle deaths");
                        try
                        {
                            if(LocalSkyTowerOpeningStory.Layer(run.Definition,room))LocalSkyTowerOpeningStory.RequireBaseDeaths(account,await ReadAssets(),run,room);
                            else LocalStormLaneStory.RequireBaseDeaths(account,await ReadAssets(),run,room);
                        }
                        catch(InvalidDataException error){return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                    }
                    if(room.ScriptTransfer is not null)
                    {
                        if(run.InCinematicLayer)return Result(LocalDungeonStatus.Rejected,run,reason:"Script transit does not return to its source scene");
                        if(assetsStore is null||quests is null)return Result(LocalDungeonStatus.Rejected,run,reason:"Script transit qualification is unavailable");
                        try{LocalDungeonScriptTransfers.RequireEntry(account,await ReadAssets(),run,room,quests);}
                        catch(InvalidDataException error){return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                    }
                    if(run.InCinematicLayer&&run.Definition is {Client110RelaxedStory:true}
                        &&!room.ExtraCinematicLayers.IsDefaultOrEmpty
                        &&run.CinematicLayerIndex<room.ExtraCinematicLayers.Length)
                    {
                        return Result(LocalDungeonStatus.RoomStarted,run with {InCinematicLayer=true,
                            CinematicLayerIndex=checked((byte)(run.CinematicLayerIndex+1)),
                            TransitionMode=1,LastLayerSequence=move.Sequence,PendingWisdomLayer=null,Phase=LocalDungeonPhase.Loading},true);
                    }
                    return Result(LocalDungeonStatus.RoomStarted,run with {InCinematicLayer=!run.InCinematicLayer,
                        CinematicLayerIndex=0,
                        TransitionMode=run.InCinematicLayer?(byte)2:(byte)1,LastLayerSequence=move.Sequence,PendingWisdomLayer=null,Phase=LocalDungeonPhase.Loading},true);
                }
                if(run.InCinematicInterlude)
                    return Result(LocalDungeonStatus.Rejected,run,reason:"Oculus cinematic interlude requires its scripted layer transition");
                bool scriptExit=run.InCinematicLayer&&LocalDungeonScriptTransfers.IsExit(run,room,move.X,move.Y);
                // Native MOVE_MAP mode0 leaves a cinematic layer. Ordinary cinematic scenes
                // still require their base return (GranForestTests pins that), but 疑惑之村(53)
                // exits its elevator layer with a plain move — rejecting it leaves the scene
                // descending forever, so only that exact room gets the mode0 reset.
                //
                // 中央竞技场(9609)：开场演出舞台层 655501 播完后，客户端用普通
                // MOVE_MAP mode0 直接从起始房(1,0)走到 Boss 房(0,0)，不走回基座
                // 场景；拒绝会卡在 "The cinematic must return to its base scene"。
                //
                // 第一次觉醒剧情副本(7123) 的 (3,0) 房间常只有剧情层 53663、没有
                // ScriptTransfer：剧情 ACT 播完后客户端按原生流程发普通 MOVE_MAP 到
                // (3,1)/53545。拒绝会把角色永久卡在过场层，Boss 房与任务结算都到不了。
                // 两条白名单各自独立，这里是并集：任一命中即按 mode0 退出过场层。
                if(run.InCinematicLayer&&!scriptExit)
                {
                    bool leavesByOrdinaryMove=run.Definition is {Id:53,MazeIndex:2}&&room is {X:1,Y:2,MapId:76383}
                        ||run.Definition is {Id:9609 or 100000006 or >=100000326 or >=291100428 and <=291100460}
                        ||run.Definition is {Client110RelaxedStory:true};
                    bool firstAwakeningExit=run.Definition is {Id:7123}&&room is {X:3,Y:0}&&room.CinematicLayer is {MapId:53663};
                    if(!leavesByOrdinaryMove&&!firstAwakeningExit)
                        return Result(LocalDungeonStatus.Rejected,run,reason:"The cinematic must return to its base scene");
                    run=run with {InCinematicLayer=false,CinematicLayerIndex=0,TransitionMode=0};
                }
                if(move.X==room.X&&move.Y==room.Y)return run.Phase==LocalDungeonPhase.Loading?Result(LocalDungeonStatus.RoomReplay,run)
                    :Result(LocalDungeonStatus.Rejected,run,reason:"No ordinary scene change at the current coordinates");
                bool bakalRaidDungeon=run.Definition?.Id is >=100003149u and <=100003165u;
                bool bakalAfterMoveMap=bakalRaidDungeon&&move.AllowBakalAfterMoveMap;
                bool gaeBolgMovableAfterBoss=run.Definition is {Id:100003325u,MazeIndex:1};
                if(run.DungeonCleared&&run.WeiyangEntry is null&&!bakalRaidDungeon&&!gaeBolgMovableAfterBoss)return Result(LocalDungeonStatus.Rejected,run,reason:"The completed run is awaiting settlement or return");
                if(run.Phase!=LocalDungeonPhase.Ready&&!bakalAfterMoveMap&&!(bakalRaidDungeon&&!room.Monsters.Any(m=>m.BlocksRoom)))return Result(LocalDungeonStatus.Rejected,run,reason:"Room is still loading");
                bool bakalEmptyRoomAutoClear=bakalRaidDungeon&&!room.Monsters.Any(m=>m.BlocksRoom)&&!run.ClearedRooms.Contains((room.X,room.Y));
                bool storyAutoClearMove=clientDelegatedCombat&&assetsStore is not null&&quests is not null&&!scriptExit
                    &&run.Definition is {Client110RelaxedStory:true,AllowMoveWithLivingMonsters:false}
                    &&!(room.MapId==16408&&run.VillageElevator is not null)
                    &&run.Definition.Id is not (100000197u or 100002987u or 100002988u)
                    &&room.Monsters.Any(m=>m.BlocksRoom)&&!run.ClearedRooms.Contains((room.X,room.Y));
                LocalDungeonRoom destination;
                try
                {
                    var navRun=(storyAutoClearMove||bakalEmptyRoomAutoClear)?run with {ClearedRooms=run.ClearedRooms.Add((room.X,room.Y))}:run;
                    if(bakalAfterMoveMap)
                    {
                        destination=run.Definition!.Rooms.FirstOrDefault(r=>r.X==move.X&&r.Y==move.Y)
                            ??throw new InvalidDataException($"Bakal after-move target ({move.X},{move.Y}) does not exist in dungeon {run.Definition.Id}");
                    }
                    else
                    {
                        destination=scriptExit?LocalDungeonScriptTransfers.Destination(run,room,move.X,move.Y)
                            :LocalDungeonNavigation.Destination(navRun,move.X,move.Y,move.ReceivedAt,move.VillageLandingSentAt);
                        if(!scriptExit)destination=LocalDungeonNavigation.PrepareMemoryLandBossRoom(navRun,destination);
                    }
                    if(run.DungeonCleared&&run.WeiyangEntry is not null)
                    {
                        if(assetsStore is null)throw new InvalidDataException("Weiyang backtracking requires permanent clear receipts");
                        await store.ValidateLocalCharacterAsync(account,token);
                        LocalWeiyangCompletion.RequireBacktrack(account,await ReadAssets(),run,destination,move.PartyFollower);
                    }
                }
                catch(InvalidDataException ex){return Result(LocalDungeonStatus.Rejected,run,reason:ex.Message);}
                var nextClearedRooms=(storyAutoClearMove||bakalEmptyRoomAutoClear)?run.ClearedRooms.Add((room.X,room.Y)):run.ClearedRooms;
                var nextInitializedRooms=run.InitializedRooms;
                var moveDefinition=run.Definition!;
                if(!move.ExtraRoomMonsters.IsDefaultOrEmpty)
                {
                    var existingCodes=destination.Monsters.Select(m=>m.Code).ToHashSet();
                    var toAppend=move.ExtraRoomMonsters.Where(m=>!existingCodes.Contains(m.Code)).ToImmutableArray();
                    if(!toAppend.IsEmpty)
                    {
                        destination=destination with {Monsters=destination.Monsters.AddRange(toAppend)};
                        var updatedRooms=moveDefinition.Rooms.Select(r=>r.X==destination.X&&r.Y==destination.Y?destination:r).ToImmutableArray();
                        var updatedStart=moveDefinition.Start.X==destination.X&&moveDefinition.Start.Y==destination.Y?destination:moveDefinition.Start;
                        moveDefinition=moveDefinition with {Start=updatedStart,Rooms=updatedRooms};
                        nextInitializedRooms=nextInitializedRooms.Remove((destination.X,destination.Y));
                        nextClearedRooms=nextClearedRooms.Remove((destination.X,destination.Y));
                    }
                }
                var changed=run with {Definition=moveDefinition,Room=destination,MerchantSummon=null,InCinematicLayer=false,TransitionMode=0,Phase=LocalDungeonPhase.Loading,Visited=run.Visited.Add((destination.X,destination.Y)),InitializedRooms=nextInitializedRooms,ClearedRooms=nextClearedRooms,PendingBossCleanup=ImmutableDictionary<ushort,LocalDungeonPendingCleanup>.Empty,PendingWisdomLayer=null,AbaddonClock=null};
                ushort moveCost=moveDefinition.RoomFatigueCost;
                if(moveDefinition.OperationHope is {} hopeLayout)
                {
                    moveCost=hopeLayout.MoveCost(room,destination);
                    changed=changed with {Definition=LocalOperationHopeLayout.EnterRoom(moveDefinition,destination)};
                }
                changed=LocalLostLandObjectDrops.SealRoom(changed,destination,character.Id,itemTemplates);
                if(!bakalAfterMoveMap&&assetsStore is not null&&(storyAutoClearMove||LocalDungeonCheckpoint.Supports(changed)||moveCost!=0&&!run.Visited.Contains((destination.X,destination.Y))))
                {
                    var assets=context.Snapshot.Get<LocalAssetsSnapshot>();
                    if(assets is null||!assets.Current(account))assets=await ReadAssets();
                    var nextAssets=assets;
                    var next=character;
                    if(storyAutoClearMove)
                    {
                        string key=LocalDungeonCombatRules.RoomKey(run,room);
                        string input=JsonSerializer.Serialize(new {Source="Client110StoryMoveClear",Version=LocalDungeonCombatRules.Version,
                            account.Account,account.OwnerGuid,account.Epoch,Character=character.Id,run.RunId,moveDefinition.Id,
                            moveDefinition.MazeIndex,room.X,room.Y,room.MapId,Maps=LocalDungeonCombatRules.RoomMaps(room),
                            moveDefinition.ResourceHash});
                        nextAssets=LocalAssetMutations.PlanChange(account,assets,[],[],new(),new(key,input,"room-cleared:client110-story-move"));
                        next=LocalDungeonCombatRules.AdvanceRoom(next,assets,changed,room,quests!);
                    }
                    var progress=LocalProgressionRules.ChargeFatigue(next.Gameplay.Progression,DateTimeOffset.UtcNow,false,cost:run.Visited.Contains((destination.X,destination.Y))?(ushort)0:moveCost,
                        luck:moveDefinition.AllowsOrdinaryMonsterDrops?luck:null);
                    next=next with {Gameplay=next.Gameplay with {Progression=progress}};
                    next=LocalDungeonCheckpoint.Capture(next,changed);
                    IPreparedLocalAssetsWrite write;
                    try{write=await assetsStore.PrepareGameplayChangeAsync(account,assets,next,nextAssets,token);}
                    catch(LocalEntryPersistenceException){return Result(LocalDungeonStatus.Rejected,run,reason:"Move preparation rolled back");}
                    catch(InvalidDataException error){return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                    try{LocalPreparedGameplayProof.Validate(write,account,assets,next,nextAssets);return new("LocalDungeon",Prepared:new EntryPrepared(write,changed,LocalDungeonStatus.RoomStarted,account,assets,run));}
                    catch(InvalidDataException error){write.Dispose();return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                    catch{write.Dispose();throw;}
                }
                if(bakalAfterMoveMap)
                    return new("LocalDungeon",new LocalDungeonOutcome(LocalDungeonStatus.RoomStarted,account,changed,true){ClearSettlementState=true});
                return Result(LocalDungeonStatus.RoomStarted,changed,true);
            case LocalDungeonLoadedCommand loaded:
                if(loaded.ExpectedRoom is { } expectedRoom && (run.Room is null || expectedRoom!=(run.RunId,run.Room.X,run.Room.Y)))
                    return Result(LocalDungeonStatus.Rejected,run,reason:"Party load source room changed");
                if(!current || run.Phase is not (LocalDungeonPhase.Loading or LocalDungeonPhase.Ready))
                    return Result(LocalDungeonStatus.Rejected,run,reason:"No run is awaiting load completion");
                var loadedRoom=run.Room??run.Definition!.Start;
                if(loaded.NativeRequestIsNew==false&&LocalWisdomStory.OculusSequence(run.Definition,loadedRoom))
                    return Result(LocalDungeonStatus.LoadReplay,run);
                if(run.InCinematicLayer)
                {
                    if(run.Phase==LocalDungeonPhase.Ready)return Result(LocalDungeonStatus.LoadReplay,run);
                    if(run.InCinematicInterlude)
                        return Result(LocalDungeonStatus.Loaded,run with {Phase=LocalDungeonPhase.Ready},true);
                    if(LocalStormLaneStory.Layer(run.Definition,loadedRoom)||LocalSkyTowerOpeningStory.Layer(run.Definition,loadedRoom)||LocalSkyTowerFinaleStory.Layer(run.Definition,loadedRoom))
                    {
                        var battleLayer=loadedRoom.CinematicLayer!;
                        // Keep the base deaths, but require a new clear fact for
                        // the layer's separately allocated actors at this cell.
                        var battle=run with {Phase=LocalDungeonPhase.Ready,Room=battleLayer,
                            InCinematicLayer=false,TransitionMode=0,
                            InitializedLayers=run.InitializedLayers.Add((battleLayer.X,battleLayer.Y)),
                            ClearedRooms=run.ClearedRooms.Remove((battleLayer.X,battleLayer.Y))};
                        return Result(LocalDungeonStatus.Loaded,battle,true);
                    }
                    if(run.Definition!.Id==100000326&&loadedRoom.CinematicLayer is {} combatLayer&&combatLayer.MapId==100001178U)
                    {
                        // 颠倒的世界等剧情战斗舞台层：Loaded 后把 Room 换成舞台层，按普通房间战斗；
                        // 舞台层地图 100001178 同时是任务12308 的 [clear map] 目标。
                        var swapped=run with {Phase=LocalDungeonPhase.Ready,Room=combatLayer,
                            InCinematicLayer=false,TransitionMode=0,
                            ClearedRooms=run.Definition.Client110RelaxedStory
                                ?run.ClearedRooms.Remove((combatLayer.X,combatLayer.Y)):run.ClearedRooms,
                            InitializedRooms=run.InitializedRooms.Add((combatLayer.X,combatLayer.Y))};
                        return Result(LocalDungeonStatus.Loaded,swapped,true);
                    }
                    // 倒塌的王座：基础电影12969只换场；目标层12998才销毁阻塞占位物。
                    // 保留层的独立actor与清房事实，Loaded本身不能完成任务。
                    if(run.Definition!.Id==100002482&&loadedRoom.CinematicLayer is {} finaleLayer&&finaleLayer.MapId==100003347U)
                    {
                        run=run with {InCinematicLayer=false,TransitionMode=0,Room=finaleLayer};
                        loadedRoom=finaleLayer;
                    }
                    else
                        return Result(LocalDungeonStatus.Loaded,run with {Phase=LocalDungeonPhase.Ready,
                            InitializedLayers=run.InitializedLayers.Add((loadedRoom.X,loadedRoom.Y))},true);
                }
                var ready=run with {Phase=LocalDungeonPhase.Ready,InitializedRooms=run.InitializedRooms.Add((loadedRoom.X,loadedRoom.Y))};
                var loadedStatus=run.Phase==LocalDungeonPhase.Ready?LocalDungeonStatus.LoadReplay:LocalDungeonStatus.Loaded;
                if(loadedStatus==LocalDungeonStatus.Loaded&&run.VillageElevator is null&&run.Definition?.Id==53
                    &&loadedRoom.MapId==16408&&loadedRoom.Monsters.Any(m=>m is {Code:56716,SpecialPassiveObjectIndex:0}))
                    ready=ready with {VillageElevator=LocalVillageElevator.Start(loaded.ReceivedAt,run.ClearedRooms.Contains((loadedRoom.X,loadedRoom.Y)))};
                // An empty practice floor stays open until the player leaves it.
                if(clientDelegatedCombat&&assetsStore is not null&&quests is not null&&run.Definition is {IsTrainingRoom:false}
                    &&loadedRoom.Monsters.All(m=>!m.BlocksRoom)
                    &&!run.ClearedRooms.Contains((loadedRoom.X,loadedRoom.Y))
                    &&!LocalQuestsRules.HasPendingMonsterKillInRoom(character,quests,ready,loadedRoom))
                {
                    var assets=context.Snapshot.Get<LocalAssetsSnapshot>();
                    if(assets is null||!assets.Current(account))assets=await ReadAssets();
                    string key=LocalDungeonCombatRules.RoomKey(ready,loadedRoom);
                    string input=JsonSerializer.Serialize(new {Source="ServerGeneratedEmptyRoom",Version=LocalDungeonCombatRules.Version,
                        account.Account,account.OwnerGuid,account.Epoch,Character=character.Id,ready.RunId,run.Definition!.Id,
                        run.Definition.MazeIndex,loadedRoom.X,loadedRoom.Y,loadedRoom.MapId,Maps=LocalDungeonCombatRules.RoomMaps(loadedRoom),
                        run.Definition.ResourceHash,Spawns=loadedRoom.Monsters});
                    var nextAssets=LocalAssetMutations.PlanChange(account,assets,[],[],new(),new(key,input,"room-cleared:no-blocking-spawns"));
                    var nextCharacter=LocalDungeonCombatRules.AdvanceRoom(character,assets,ready,loadedRoom,quests);
                    ready=ready with {ClearedRooms=ready.ClearedRooms.Add((loadedRoom.X,loadedRoom.Y))};
                    // 无阻塞 spawn 的 Boss 房是剧本/脚本清场：进入即视为通关，写入与战斗清场
                    // 相同的 DungeonCleared 事实并推进 DungeonCleared 任务事件，后续由 Host
                    // 合成原生 C117 进结算（3260 黄金矿洞 map70107 只有友方 NPC）。
                    // 但若 Boss 房带有含阻塞怪的剧情战斗层（如 110CN 开场演出后切层打 Boss），
                    // 不可在空基座提前写死 DungeonCleared，须交由层内战斗完成结算。
                    if(loadedRoom.X==run.Definition!.BossX&&loadedRoom.Y==run.Definition.BossY
                        &&run.Definition.Id!=100003126u
                        &&!LocalDungeonCombatRules.IsBakalCorridorDungeon(run.Definition)
                        &&!LocalWeiyangStory.Layer(run.Definition,loadedRoom)
                        &&!(LocalWisdomStory.Layer(run.Definition,loadedRoom)&&loadedRoom.CinematicLayer!.Monsters.Any(m=>m.BlocksRoom)))
                    {
                        long clearedAt=System.Diagnostics.Stopwatch.GetTimestamp();
                        uint elapsed=run.StartedAtTimestamp<=0||clearedAt<run.StartedAtTimestamp?0
                            :(uint)Math.Min(uint.MaxValue,(clearedAt-run.StartedAtTimestamp)*1000d/System.Diagnostics.Stopwatch.Frequency);
                        ready=ready with {DungeonCleared=true,ClearElapsedMilliseconds=elapsed};
                        nextCharacter=LocalQuestsRules.AdvanceDungeon(nextCharacter,assets,
                            LocalQuestDungeonEvent.Cleared(run,loadedRoom.MapId),quests);
                    }
                    nextCharacter=LocalDungeonCheckpoint.Capture(nextCharacter,ready);
                    IPreparedLocalAssetsWrite write;
                    try{write=await assetsStore.PrepareGameplayChangeAsync(account,assets,nextCharacter,nextAssets,token);}
                    catch(LocalEntryPersistenceException){return Result(LocalDungeonStatus.Rejected,run,reason:"Empty-room load preparation rolled back");}
                    catch(InvalidDataException error){return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                    try{LocalPreparedGameplayProof.Validate(write,account,assets,nextCharacter,nextAssets);return new("LocalDungeon",
                        Prepared:new EntryPrepared(write,ready,loadedStatus,account,assets,run));}
                    catch(InvalidDataException error){write.Dispose();return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                    catch{write.Dispose();throw;}
                }
                if(loadedStatus==LocalDungeonStatus.Loaded&&assetsStore is not null&&LocalDungeonCheckpoint.Supports(ready))
                {
                    var assets=await ReadAssets();var savedCharacter=LocalDungeonCheckpoint.Capture(character,ready);
                    IPreparedLocalAssetsWrite write;
                    try{write=await assetsStore.PrepareGameplayChangeAsync(account,assets,savedCharacter,assets,token);}
                    catch(LocalEntryPersistenceException){return Result(LocalDungeonStatus.Rejected,run,reason:"Checkpoint preparation rolled back");}
                    catch(InvalidDataException error){return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                    try{LocalPreparedGameplayProof.Validate(write,account,assets,savedCharacter,assets);return new("LocalDungeon",
                        Prepared:new EntryPrepared(write,ready,loadedStatus,account,assets,run));}
                    catch(InvalidDataException error){write.Dispose();return Result(LocalDungeonStatus.Rejected,run,reason:error.Message);}
                    catch{write.Dispose();throw;}
                }
                return loadedStatus==LocalDungeonStatus.LoadReplay?Result(loadedStatus,run):Result(loadedStatus,ready,true);
            case LocalDungeonSyncClearedRoomsCommand syncCleared:
                if(!current||run.Phase is not (LocalDungeonPhase.Loading or LocalDungeonPhase.Ready)||run.Definition is null)
                    return Result(LocalDungeonStatus.Rejected,run,reason:"No active dungeon run to synchronize cleared rooms");
                var mergedCleared=run.ClearedRooms;
                if(!syncCleared.Rooms.IsDefaultOrEmpty)
                {
                    foreach(var cell in syncCleared.Rooms)
                        mergedCleared=mergedCleared.Add(cell);
                }
                bool promoteCleared=syncCleared.MarkDungeonCleared&&!run.DungeonCleared;
                if(mergedCleared==run.ClearedRooms&&!promoteCleared)
                    return Result(LocalDungeonStatus.RoomReplay,run);
                var syncedRun=run with {ClearedRooms=mergedCleared};
                if(promoteCleared)
                {
                    long clearedAt=System.Diagnostics.Stopwatch.GetTimestamp();
                    uint elapsed=run.StartedAtTimestamp<=0||clearedAt<run.StartedAtTimestamp?0
                        :(uint)Math.Min(uint.MaxValue,(clearedAt-run.StartedAtTimestamp)*1000d/System.Diagnostics.Stopwatch.Frequency);
                    syncedRun=syncedRun with {DungeonCleared=true,ClearElapsedMilliseconds=elapsed};
                }
                return Result(LocalDungeonStatus.Loaded,syncedRun,true);
            default:throw new InvalidOperationException("Unexpected dungeon command");
        }
    }
    private sealed class EntryPrepared(IPreparedLocalAssetsWrite write,LocalDungeonState run,LocalDungeonStatus result,
        LocalAccountSnapshot before,LocalAssetsSnapshot assets,LocalDungeonState oldRun,LocalDungeonActorSpace? actorSpace=null) : IPreparedCommandEffect
    {
        public CommandEffect Success { get; }=new("LocalDungeon",new LocalDungeonOutcome(result,write.ProposedAccount,run,true){Assets=write.ProposedAssets,ActorSpace=actorSpace});
        public CommandEffect? Commit(){try{write.Commit();return null;}catch(LocalEntryPersistenceException){write.Dispose();return new("LocalDungeon",
            new LocalDungeonOutcome(LocalDungeonStatus.Rejected,before,oldRun,Reason:"Commit rolled back"){Assets=assets});}}
        public void Dispose()=>write.Dispose();
    }
}
