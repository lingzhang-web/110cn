using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace Serve100.Game;

public abstract record LocalCommerceCommand(ushort Sequence) : SessionCommand;
public sealed record LocalCashPackageOpenCommand(ushort Seq,ushort Slot) : LocalCommerceCommand(Seq)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<byte> Body {get;init;}
    public ImmutableArray<LocalGiftBoxSelection> Selections { get; init; }=[];
    public ushort RequestOpcode { get; init; }=510;
    public byte Category { get; init; }
    public byte Subcategory { get; init; }
    public bool RandomRequest { get; init; }
    public uint OpenCount { get; init; }=1;
    public ImmutableArray<LocalGiftBoxRequestChoices> Candidates { get; init; }=[];
}
public sealed record LocalNpcBuyCommand(ushort Seq,uint Template,uint Count,uint Npc,uint Shop) : LocalCommerceCommand(Seq)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? DisplayedWeek {get; init;}
    // 110CN C21 尾部 U8(buyKind 0..6)；时空石商店以 2 表示材料购买。
    public byte BuyKind { get; init; }
}
public sealed record LocalCashBuyCommand(ushort Seq,ImmutableArray<uint> Commodities) : LocalCommerceCommand(Seq)
{
    public LocalCashBuyCommand(ushort seq,uint commodity) : this(seq,[commodity]) { }
    public uint Commodity=>Commodities.IsDefaultOrEmpty?0:Commodities[0];
    public bool AllowAnyDeathRevivalCoinSku {get;init;}
    public bool AllowLivingDungeonPurchase {get;init;}
    public ImmutableArray<LocalCashBuySelection> Selections {get;init;}=[];
    public ImmutableArray<LocalCashBuySelection> Lines=>Selections.IsDefaultOrEmpty
        ?Commodities.Select(id=>new LocalCashBuySelection(id,0,255,0)).ToImmutableArray():Selections;
}
public sealed record LocalCashBuySelection(uint Commodity,byte AvatarFlag,byte AbilityId,byte PurchaseModel)
{
    public bool MileagePage {get;init;}
    public uint CouponTemplate { get; init; }
    public ushort CouponSlot { get; init; }
    public bool Ordinary=>AvatarFlag==0 && AbilityId==255 && PurchaseModel is 0 or 255;
}
public sealed record LocalSaleInput(byte List,ushort Slot,uint Count);
public sealed record LocalSellCommand(ushort Seq,uint Npc,uint Shop,ImmutableArray<LocalSaleInput> Rows) : LocalCommerceCommand(Seq)
{
    public bool AllowClient110Lists {get;init;}
    [System.Text.Json.Serialization.JsonIgnore] public bool? NativeRequestIsNew {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? NativeRequestPosition {get;init;}
}
public sealed record LocalDisassembleCommand(ushort Seq,byte List,ushort Tool,uint Npc,ImmutableArray<ushort> Slots) : LocalCommerceCommand(Seq)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public LocalSalvageSelection? Assistant {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool AllowClient110PetArtifacts {get;init;}

    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<byte> Body {get;init;}
}
public sealed record LocalMailReadCommand() : LocalCommerceCommand(0);
public sealed record LocalMailClaimCommand(ushort Seq,ImmutableArray<long> Ids) : LocalCommerceCommand(Seq);
public sealed record LocalMailChangeCommand(ushort Seq,ImmutableArray<long> Ids,ushort State) : LocalCommerceCommand(Seq);
public sealed record LocalSystemMailCommand(string DeliveryKey,LocalSystemMailDraft Draft,uint Created,bool PreferDirectBag=false) : LocalCommerceCommand(0)
{
    public LocalCommerceOwnerScope? ExpectedScope { get; init; }
}
public sealed record LocalGoldDebitCommand(string DeliveryKey,uint Amount,string Reason="") : LocalCommerceCommand(0)
{
    public LocalCommerceOwnerScope? ExpectedScope { get; init; }
}
public sealed record LocalGoldDebitReceiptQuery(string DeliveryKey, LocalCommerceOwnerScope Scope) : SessionCommand;
public sealed record LocalGoldDebitReceiptOutcome(bool Found) : IModuleOutcome
{
    public string Status => Found ? "GoldDebitReceiptFound" : "GoldDebitReceiptMissing";
    public ImmutableArray<IModuleState> StateChanges => [];
}
public sealed record LocalEndgameAdmissionCommand(
    string DeliveryKey,
    string ContentName,
    ushort FatigueCost=0,
    ImmutableArray<uint> RequiredTicketIds=default,
    ImmutableArray<uint> OptionalTicketIds=default,
    ImmutableArray<uint> FreeFatigueTicketIds=default,
    bool RequireFullFatigue=false) : LocalCommerceCommand(0)
{
    public LocalCommerceOwnerScope? ExpectedScope { get; init; }
    /// <summary>高优先大类门票（如强化入场券），大类内再按限时优先 > 候选序 > 栏位序消耗。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<uint> PriorityTicketIds { get; init; } = default;
}
public static partial class LocalEndgameAdmissionRules
{
    public static bool UsableTicket(LocalAssetsSnapshot assets,LocalItemAsset row,long nowUnix)
        =>row.Template.Kind==LocalItemKind.Stackable&&row.Count>0&&LocalItemQuickSlots.OpenInventory(row,assets)
            &&!row.Raw119.IsDefault&&!row.Detail.IsDefault&&LocalItemRules.OrdinaryUsable(row)
            &&!LocalFixedExpirationPolicy.IsExpired(row,nowUnix);
}
public sealed record LocalCommerceOwnerScope(string Account, Guid Owner, long Epoch, ushort CharacterId, long SelectionGeneration)
{
    public bool Matches(LocalAccountSnapshot? account, LocalChannelState? channel)
        => account is not null && account.Account == Account && account.OwnerGuid == Owner
            && account.Epoch == Epoch && account.Selected?.Id == CharacterId
            && (channel?.SelectionGeneration ?? 0) == SelectionGeneration;
}
public enum LocalCommerceStatus { Bought,CashBought,PackageOpened,Sold,Disassembled,MailRead,MailClaimed,MailChanged,MailDelivered,Replayed,Rejected,LeaseLost,PersistenceFailure,MagicSealRemoved,AvatarBoxOpened,GoldExpanded,EquipmentRepaired,InventoryDiscarded,SkillMaterialConsumed,AccountCargoUpgraded,AccountCargoGoldTransferred,EquipmentMaterialConsumed,GoldDebited,EndgameAdmitted,MagicSealChanged }
public enum LocalNpcPurchaseStage { Owner, SceneEligibility, ReadAssets, MerchantEligibility, ProductCatalog, PurchaseRules, Prepare, Commit }
public sealed record LocalCommerceReplay(string Request,long Revision,long AccountRevision,LocalCommerceOutcome Result) : IModuleState
{
    public string Scene { get; init; }="";
    public static LocalCommerceReplay? AfterAutomaticAwakening(LocalCommerceReplay? replay,LocalAccountSnapshot beforeAccount,
        LocalAssetsSnapshot before,LocalAccountSnapshot afterAccount,LocalAssetsSnapshot after)
    {
        // Contract activation's follow-up skill-only commit must not turn the
        // immediately repeated purchase into another payment or item consume.
        // Previously stale or other-owner replay facts remain stale.
        if(replay is null||!replay.Result.PremiumChanged||replay.Revision!=before.Revision||replay.AccountRevision!=before.AccountRevision
            ||replay.Result.Account.OwnerGuid!=beforeAccount.OwnerGuid||replay.Result.Account.Epoch!=beforeAccount.Epoch
            ||replay.Result.Account.Selected?.Id!=beforeAccount.Selected?.Id
            ||replay.Result.Account.Selected?.Revision!=beforeAccount.Selected?.Revision)return null;
        if(afterAccount.OwnerGuid!=beforeAccount.OwnerGuid||afterAccount.Epoch!=beforeAccount.Epoch
            ||afterAccount.Selected?.Id!=beforeAccount.Selected?.Id
            ||!LocalItemRules.SameAssets(before with {Revision=after.Revision,AccountRevision=after.AccountRevision},after))
            throw new InvalidDataException("Automatic skill recovery cannot preserve commerce replay across unrelated asset changes");
        return replay with {Revision=after.Revision,AccountRevision=after.AccountRevision,
            Result=replay.Result with {Account=afterAccount,Assets=after}};
    }
}
public sealed record LocalDisassemblySource(ushort Slot,uint Template,byte Reinforcement,byte Forge,byte AmplificationType,
    ushort AmplificationValue,byte CoreReinforcement,byte CoreForge,byte CoreAmplificationType,ushort CoreAmplificationValue)
{
    public static LocalDisassemblySource From(LocalItemAsset row)=>new(row.Slot,row.Template.TemplateId,row.Attributes.Reinforcement,
        row.Attributes.Forge,row.Attributes.AmplificationType,row.Attributes.AmplificationValue,row.Raw119[10],row.Raw119[0x57],
        row.Raw119[19],BinaryPrimitives.ReadUInt16LittleEndian(row.Raw119.AsSpan(20,2)));
    public bool SupportedUpgrade()=>Reinforcement<=31 && Forge<=8 && AmplificationType<=4 && (AmplificationType!=0 || AmplificationValue==0);
    public bool MatchesCore()=>CoreReinforcement==Reinforcement && CoreForge==Forge
        && CoreAmplificationType==AmplificationType && CoreAmplificationValue==AmplificationValue;
}
public sealed record LocalCommerceOutcome(LocalCommerceStatus Result,LocalAccountSnapshot Account,LocalAssetsSnapshot? Assets,
    ImmutableArray<LocalAssetGrantResult> Grants=default,ImmutableArray<(long Mail,long Claim)> Claims=default,long MailId=0,
    bool Apply=false,string? Reason=null,ushort Error=4,LocalCommerceReplay? Replay=null) : IModuleOutcome
{
    public string Status=>Result.ToString();
    public ushort? FailureError => Result is LocalCommerceStatus.Rejected or LocalCommerceStatus.PersistenceFailure or LocalCommerceStatus.LeaseLost ? Error : null;
    // A repeated claim needs the original asset changes even after the session published its new inventory.
    public LocalAssetsSnapshot? MailClaimBeforeAssets { get; init; }
    public LocalGiftFailure GiftFailure {get;init;}
    public LocalNpcPurchaseStage? NpcPurchaseStage { get; init; }
    public LocalDisassemblySource? DisassemblySource {get;init;}
    public bool RefreshSkillStyles {get;init;}
    public bool RefreshCharacterSlots {get;init;}
    public bool RefreshPets { get; init; }
    public bool RefreshCommonInventory {get;init;}
    public bool RefreshPersonalCargo { get; init; }
    public bool RefreshExtendedPersonalCargo { get; init; }
    public bool CargoStageGiftApplied { get; init; }
    public bool RefreshAccountCargo { get; init; }
    public bool RefreshAvatarCapacity { get; init; }
    public bool RefreshNameTag { get; init; }
    public bool PremiumChanged { get; init; }
    public uint OpenedBoxTemplate { get; init; }
    public uint ConsumedTicketId { get; init; }
    public ushort ChargedFatigue { get; init; }
    public ImmutableDictionary<uint,byte> GiftRewardAttachTypes { get; init; }=ImmutableDictionary<uint,byte>.Empty;
    public ImmutableArray<LocalFateExchangeCount> ExchangeCounts { get; init; }=[];
    public LocalValorTraceCounts? ValorTraceCounts {get;init;}
    public ImmutableArray<LocalSpecialAsset> GiftSpecialGrants { get; init; }=[];
    // 开包实际抽到的完整奖励列表。回包必须用它，不能从背包差异反推：
    // 帐号共同库存/共享材料的合并行不在 Location==0，反推会漏项，导致回包空或数量不符。
    public ImmutableArray<LocalGiftBoxReward> GiftRewards { get; init; }=[];
    public ImmutableDictionary<uint,int> EpicPieceGrants {get;init;}=ImmutableDictionary<uint,int>.Empty;
    public uint GiftCoins { get; init; }
    public uint GiftGold { get; init; }
    internal Client110RepurchaseLedger? Repurchase {get;init;}
    public ImmutableArray<IModuleState> StateChanges=>!Apply || Assets is null?[]:
        Repurchase is null?(Replay is null?[Account,Assets]:[Account,Assets,Replay]):
        Replay is null?[Account,Assets,Repurchase]:[Account,Assets,Replay,Repurchase];
}

/// <summary>All commerce goes through the existing session and the shared actual asset prepared transaction.</summary>
public sealed class LocalCommerceExecutor(ILocalAssetsStore store,ILocalCommerceCatalog catalog,ILocalItemTemplates templates,ICommandExecutor inner,
    ILocalCashAvatarCatalog? avatars=null,Func<DateTimeOffset>? clock=null,
    ILocalOculusCatalog? oculus=null,TimeProvider? timeProvider=null,ILocalSkillCatalog? skills=null,ILocalMidsummer2021Catalog? midsummer=null,
    ILocalClient110GrowthCatalog? growth110=null,ILocalExpertJobCatalog? salvageExpert=null,ILocalEpicPieceCatalog? epicPieces=null) : ICommandExecutor
{
    private readonly TimeProvider _time=timeProvider??TimeProvider.System;
    private static string GoldDebitReceiptKey(string deliveryKey) => $"gold-debit:{deliveryKey}";
    public async ValueTask<CommandEffect> ExecuteAsync(SessionCommand command,CommandContext context,CancellationToken token)
    {
        if(command is LocalFateExchangeQueryCommand query)
        {
            var current=context.Snapshot.Get<LocalAccountSnapshot>()??LocalAccountSnapshot.Empty(context.SessionId);
            if(!LocalEntryRules.Owns(current,context.SessionId))return new("LocalCommerce",new LocalFateExchangeQueryOutcome(LocalFateExchangeQueryStatus.LeaseLost,current,[]));
            try
            {
                var queryRun=context.Snapshot.Get<LocalDungeonState>();
                var queryRecovery=context.Snapshot.Get<LocalTownRecovery>();
                var queryScene=LocalChannelTownScene.CaptureTown(context,current);
                var queryPlacement=LocalDungeonCommerceRules.Placement(current,queryRun,queryRecovery,
                    queryScene,context.Snapshot.Get<LocalChannelState>());
                bool queryTown=queryPlacement==LocalCommercePlacement.Town;
                var queryShop=query.Npc==LocalChallengeShopRules.Npc?LocalChallengeShopRules.Scene(current,
                    context.Snapshot.Get<LocalChannelState>(),queryRun,queryRecovery):null;
                if(query.Npc==LocalChallengeShopRules.Npc&&queryShop is null)
                    throw new InvalidDataException("Challenge shop counts require its confirmed lobby scene");
                var querySummon=!queryTown&&query.Npc==LocalDungeonMerchantSummons.Npc
                    ?LocalDungeonMerchantSummons.CurrentRoom(current,queryRun,queryRecovery,(clock?.Invoke()??_time.GetUtcNow()).ToUnixTimeMilliseconds()):null;
                if(querySummon is not null)catalog.RequireSummonedDelilah(queryRun!.Definition!,querySummon);
                else if(!queryTown&&queryShop is null&&LocalDungeonCommerceRules.CurrentRoom(current,queryRun,queryRecovery) is null
                    &&(query.Npc is not (1051 or 1052 or 1054)
                        ||LocalDungeonCommerceRules.PlacedShopRoom(current,queryRun,queryRecovery,query.Npc) is null))
                    throw new InvalidDataException("NPC count query requires a qualified merchant scene");
                var candidate=context.Snapshot.Get<LocalAssetsSnapshot>();
                var assets=await store.ReadAssetsAsync(current,candidate?.BelongsTo(current)==true?candidate:null,token);LocalAssetsRules.Validate(assets,current);
                if(candidate?.Current(current)==true&&candidate.LastMove is {} replay&&LocalItemRules.SameAssets(candidate,assets))
                    assets=assets with {LastMove=replay};
                var buyer=queryShop is null?queryScene?.TownCharacter(current)??current.Selected!:LocalChallengeShopRules.Buyer(current,queryShop);
                // The summoned shop has one material exchange without a purchase limit.
                var counts=querySummon is not null?ImmutableArray<LocalFateExchangeCount>.Empty
                    :LocalNpcPurchaseExecutor.Counts(catalog,buyer,assets,query.Npc,clock?.Invoke()??DateTimeOffset.UtcNow,queryTown||queryShop is not null?null:queryRun);
                return new("LocalCommerce",new LocalFateExchangeQueryOutcome(LocalFateExchangeQueryStatus.Projected,current,counts){Assets=assets});
            }
            catch(LocalEntryLeaseException){return new("LocalCommerce",new LocalFateExchangeQueryOutcome(LocalFateExchangeQueryStatus.LeaseLost,current,[]));}
            catch(Exception error) when(error is InvalidDataException or LocalEntryPersistenceException)
            {return new("LocalCommerce",new LocalFateExchangeQueryOutcome(LocalFateExchangeQueryStatus.Rejected,current,[],error.Message));}
        }
        if (command is LocalGoldDebitReceiptQuery receiptQuery)
        {
            var owner = context.Snapshot.Get<LocalAccountSnapshot>();
            if (owner is null || !LocalEntryRules.Owns(owner, context.SessionId)
                || !receiptQuery.Scope.Matches(owner, context.Snapshot.Get<LocalChannelState>()))
                throw new LocalEntryLeaseException();

            var persistedAssets = await store.ReadAssetsAsync(owner, token);
            LocalAssetsRules.Validate(persistedAssets, owner);
            return new("LocalCommerce", new LocalGoldDebitReceiptOutcome(
                persistedAssets.Receipts.ContainsKey(GoldDebitReceiptKey(receiptQuery.DeliveryKey))));
        }
        if(command is not LocalCommerceCommand commerce)return await inner.ExecuteAsync(command,context,token);
        if(commerce is LocalSkillMaterialConsumeCommand)return await new LocalSkillMaterialConsumeExecutor(store,templates).ExecuteAsync(command,context,token);
        if(commerce is LocalEquipmentMaterialConsumeCommand)return await new LocalEquipmentMaterialConsumeExecutor(store,templates,catalog,clock).ExecuteAsync(command,context,token);
        if(commerce is LocalMidsummer2021Command)return await new LocalMidsummer2021Executor(store,midsummer,clock).ExecuteAsync(command,context,token);
        var account=context.Snapshot.Get<LocalAccountSnapshot>()??LocalAccountSnapshot.Empty(context.SessionId);
        var published=context.Snapshot.Get<LocalAssetsSnapshot>();
        var npcStage=LocalNpcPurchaseStage.Owner;
        LocalDisassemblySource? disassemblySource=null;
        uint openedBoxTemplate=0;
        CommandEffect Failure(LocalCommerceStatus result,string? reason=null,ushort error=4,LocalGiftFailure giftFailure=default,bool npcBagFull=false)
        {
            if(commerce is LocalNpcBuyCommand)error=npcBagFull?(ushort)4:(ushort)0;
            return new("LocalCommerce",new LocalCommerceOutcome(result,account,published,Reason:reason,Error:error)
                {OpenedBoxTemplate=openedBoxTemplate,GiftFailure=giftFailure,DisassemblySource=disassemblySource,NpcPurchaseStage=commerce is not LocalNpcBuyCommand?null:result==LocalCommerceStatus.LeaseLost?LocalNpcPurchaseStage.Owner:npcStage});
        }
        if(!LocalEntryRules.Owns(account,context.SessionId))return Failure(LocalCommerceStatus.LeaseLost);
        var expectedScope = commerce switch
        {
            LocalEndgameAdmissionCommand admission => admission.ExpectedScope,
            LocalSystemMailCommand delivery => delivery.ExpectedScope,
            LocalGoldDebitCommand debit => debit.ExpectedScope,
            _ => null
        };
        if (expectedScope is not null && !expectedScope.Matches(account, context.Snapshot.Get<LocalChannelState>()))
            return Failure(LocalCommerceStatus.LeaseLost, "Commerce owner or character selection changed");
        npcStage=LocalNpcPurchaseStage.SceneEligibility;
        var run=context.Snapshot.Get<LocalDungeonState>();var recovery=context.Snapshot.Get<LocalTownRecovery>();
        var challengeShop=commerce is LocalNpcBuyCommand challengeBuy&&LocalChallengeShopRules.IsProduct(challengeBuy)
            ?LocalChallengeShopRules.Scene(account,context.Snapshot.Get<LocalChannelState>(),run,recovery):null;
        var townScene=LocalChannelTownScene.CaptureTown(context,account);
        var townCharacter=townScene?.TownCharacter(account)??account.Selected;
        bool oculusScene=townScene is null&&(LocalOculusCommerceRules.IsDungeon(run)||context.Snapshot.Get<LocalChannelState>()?.Kind==LocalChannelKind.Oculus);
        var placement=LocalDungeonCommerceRules.Placement(account,run,recovery,townScene,context.Snapshot.Get<LocalChannelState>());
        bool town=placement==LocalCommercePlacement.Town;
        bool deathCoin=commerce is LocalCashBuyCommand && run is not null && LocalRevivalRules.Active(account,run)
            && run.Death is not null && !LocalRevivalRules.Due(run,_time.GetTimestamp(),_time.TimestampFrequency)
            && recovery?.Current(account)!=true && account.Selected!.Gameplay.Initialized && account.Selected.Gameplay.Progression.Hp==0
            && context.Snapshot.Get<LocalDungeonSettlementState>()?.Current(account,run)!=true
            && run.Room is {} deathRoom && run.InitializedRooms.Contains((deathRoom.X,deathRoom.Y))
            && LocalDungeonNavigation.OrderedRooms(run.Definition!).Contains(deathRoom);
        try
        {
            // The 110 cash mall belongs to the inventory owner, not a room NPC.
            // Preserve the separate countdown-coin path, town selection UI (Selecting),
            // and stale foreign-run town fallback; reject loading/uninitialized/dead dungeon rooms.
            bool dungeonCash=commerce is LocalCashBuyCommand {AllowLivingDungeonPurchase:true}
                && !deathCoin && townScene is null && run is not null && run.Current(account)
                && run.Phase is not (LocalDungeonPhase.Idle or LocalDungeonPhase.Selecting);
            var cashRoom=dungeonCash?LocalDungeonCommerceRules.LoadedRoom(account,run,recovery):null;
            if(dungeonCash&&(cashRoom is null||run!.SharedPartyGeneration!=Guid.Empty
                &&!LocalPartyDungeonGuardExecutor.CurrentSharedScene(context.Snapshot,account,run)))
                return Failure(LocalCommerceStatus.Rejected,"Cash purchase requires the current living loaded dungeon room",20);
            // Manual disposal belongs to the living inventory owner, not a merchant.
            // A stale/transitioning run must not fall back to the retained town coordinates.
            var discardRoom=commerce is LocalInventoryDiscardCommand&&run is {Phase:not LocalDungeonPhase.Idle}
                ?LocalDungeonCommerceRules.LoadedRoom(account,run,recovery):null;
            if(commerce is LocalInventoryDiscardCommand&&run is {Phase:not LocalDungeonPhase.Idle}
                &&(discardRoom is null||run.SharedPartyGeneration!=Guid.Empty
                    &&!LocalPartyDungeonGuardExecutor.CurrentSharedScene(context.Snapshot,account,run)))
                return Failure(LocalCommerceStatus.Rejected,"Inventory discard requires the current living loaded dungeon room");
            // Unsealing magic-sealed equipment belongs to the living inventory owner, not a room merchant.
            var unsealRoom=commerce is LocalMagicSealCommand&&run is {Phase:not LocalDungeonPhase.Idle}
                ?LocalDungeonCommerceRules.LoadedRoom(account,run,recovery):null;
            if(commerce is LocalMagicSealCommand&&run is {Phase:not LocalDungeonPhase.Idle}
                &&(unsealRoom is null||run.SharedPartyGeneration!=Guid.Empty
                    &&!LocalPartyDungeonGuardExecutor.CurrentSharedScene(context.Snapshot,account,run)))
                return Failure(LocalCommerceStatus.Rejected,"Magic-seal unsealing requires the current living loaded dungeon room");
            bool quick=commerce is LocalEquipmentRepairCommand {Quick:1};
            bool oneClick=commerce is LocalEquipmentRepairCommand {OneClick:true} && run is not null
                && (run.SharedPartyGeneration==Guid.Empty || LocalPartyDungeonGuardExecutor.CurrentSharedScene(context.Snapshot,account,run));
            bool portable=quick||oneClick;
            bool emergencyCubeShop=catalog.AllowsAccountCargoPurchaseMaterials&&commerce is LocalNpcBuyCommand {Npc:0,Shop:280};
            bool rescuedMerchant=oculusScene&&!portable&&!emergencyCubeShop&&discardRoom is null&&unsealRoom is null&&cashRoom is null;
            var loaded=commerce is LocalEquipmentRepairCommand && !town && !rescuedMerchant
                ?LocalDungeonCommerceRules.LoadedRoom(account,run,recovery):null;
            uint placedMerchant=loaded is not null && !portable?catalog.PlacedRepairMerchant(loaded):0;
            uint repairMerchant=portable?0:placedMerchant==0?1000:placedMerchant;
            var summonedRoom=!town&&!rescuedMerchant&&!portable&&!emergencyCubeShop&&placedMerchant==0&&discardRoom is null
                &&(commerce is LocalEquipmentRepairCommand
                    or LocalSellCommand {Npc:LocalDungeonMerchantSummons.Npc,Shop:LocalDungeonMerchantSummons.Shop}
                    or LocalNpcBuyCommand {Npc:LocalDungeonMerchantSummons.Npc,Shop:LocalDungeonMerchantSummons.Shop})
                ?LocalDungeonMerchantSummons.CurrentRoom(account,run,recovery,(clock?.Invoke()??_time.GetUtcNow()).ToUnixTimeMilliseconds()):null;
            var requestTime=clock?.Invoke()??_time.GetUtcNow();
            long nowUnixSeconds=requestTime.ToUnixTimeSeconds();
            var owlCargoRoom=!town&&commerce is LocalAccountCargoGoldCommand or LocalAccountCargoUpgradeCommand
                &&run is {Phase:not LocalDungeonPhase.Idle}
                ?LocalDungeonOwlSummons.PreAuthorizedRoom(context.Snapshot,account,run,published,nowUnixSeconds):null;
            var emergencyCubeRoom=emergencyCubeShop&&!town&&run is {Phase:not LocalDungeonPhase.Idle}
                ?LocalDungeonCommerceRules.LoadedRoom(account,run,recovery):null;
            // A town valor-trace C22 can repeat the last opened shop ID, even a Lost Land shop.
            // Preserve the explicit trader until the source stack or exact receipt is checked.
            bool traceMerchant=town && commerce is LocalSellCommand candidateSale
                && catalog.ValorTraceTrade?.Merchants.Contains(candidateSale.Npc)==true;
            // 同一原因：时空石商店的 C22 也携带残留 ShopId，不能用它绑定失落之地商店。
            bool tradingMerchant=town && commerce is LocalSellCommand tradingSale
                && catalog.TradingSystemTrade?.Merchants.Contains(tradingSale.Npc)==true;
            if(!traceMerchant&&!tradingMerchant)
                commerce=LocalDungeonCommerceRules.BindLostLandShop(commerce,catalog.AllowsAccountCargoPurchaseMaterials);
            uint lostLandNpc=commerce switch
            {
                LocalNpcBuyCommand buy when LocalDungeonCommerceRules.IsLostLandMaterialShop(buy.Npc,buy.Shop)=>buy.Npc,
                LocalSellCommand sale when !traceMerchant && LocalDungeonCommerceRules.IsLostLandMaterialShop(sale.Npc,sale.Shop)=>sale.Npc,
                _=>0u
            };
            var lostLandRoom=lostLandNpc!=0&&!town&&!rescuedMerchant&&!portable&&!emergencyCubeShop&&placedMerchant==0&&discardRoom is null
                ?LocalDungeonCommerceRules.PlacedShopRoom(account,run,recovery,lostLandNpc):null;
            if(catalog.AllowsAccountCargoPurchaseMaterials && lostLandNpc!=0 && lostLandRoom is null)
                return Failure(LocalCommerceStatus.Rejected,"Lost Land material trade requires the merchant in the cleared room");
            var dungeonRoom=cashRoom??discardRoom??unsealRoom??owlCargoRoom??emergencyCubeRoom??lostLandRoom??(town||rescuedMerchant||deathCoin||challengeShop is not null?null:
                portable||placedMerchant!=0?loaded:summonedRoom??LocalDungeonCommerceRules.CurrentRoom(account,run,recovery));
            bool activeRun=run is not null && run.Current(account) && run.Phase!=LocalDungeonPhase.Idle;
            bool serverAuthoritativeCommerce=commerce is LocalEndgameAdmissionCommand or LocalGoldDebitCommand or LocalSystemMailCommand;
            if(!town && !deathCoin && !serverAuthoritativeCommerce && challengeShop is null && cashRoom is null && discardRoom is null && unsealRoom is null && owlCargoRoom is null && ((!rescuedMerchant&&dungeonRoom is null)
                ||commerce is not (LocalNpcBuyCommand or LocalSellCommand or LocalDisassembleCommand or LocalEquipmentRepairCommand)))
                return Failure(LocalCommerceStatus.Rejected,placement==LocalCommercePlacement.Dungeon
                    ?"Dungeon merchant is available after the current room is cleared"
                    :"Commerce requires a ready town or qualified dungeon merchant",
                    commerce is LocalCashBuyCommand?(ushort)20:commerce is LocalAccountCargoGoldCommand?(ushort)10:(ushort)4,
                    commerce is LocalCashPackageOpenCommand or LocalAvatarBoxCommand?LocalGiftFailure.Scene:default);
            if(commerce is LocalEquipmentRepairCommand && !rescuedMerchant && (activeRun && dungeonRoom is null
                || recovery is not null && recovery.Current(account)))
                return Failure(LocalCommerceStatus.Rejected,"Equipment repair is unavailable during dungeon selection or town recovery",0);
            bool townRepair110=commerce is LocalEquipmentRepairCommand
                && (townScene is {IsClient110Scene:true} || context.Snapshot.Get<LocalChannelState>() is {RelaxedClient110Admission:true});
            if(commerce is LocalEquipmentRepairCommand repairInput)
            {LocalEquipmentRepairRules.RequireRequest(repairInput);if(!quick&&!townRepair110&&town&&townScene is null)catalog.RequireRepair(townCharacter!,repairInput.Npc);}
            npcStage=LocalNpcPurchaseStage.ReadAssets;
            if(commerce is LocalMailReadCommand && town && store is ILocalEntryStore entries
                && await entries.IsLocalEntryCurrentAsync(account,token))
            {
                _=LocalMailboxRules.Project(account.Selected!.Gameplay.Mailbox);
                return new("LocalCommerce",new LocalCommerceOutcome(LocalCommerceStatus.MailRead,account,
                    published?.Current(account)==true?published:null));
            }
            var before=await store.ReadAssetsAsync(account,published?.BelongsTo(account)==true?published:null,token);token.ThrowIfCancellationRequested();LocalAssetsRules.Validate(before,account);
            if (commerce is LocalDisassembleCommand {Assistant:{ } preview} assistant &&
                (!town || !preview.Matches(assistant,account,context.Snapshot.Get<LocalChannelState>(),before)))
                return Failure(LocalCommerceStatus.Rejected,"Salvage preview changed or item is protected");
            if(owlCargoRoom is not null&&LocalDungeonOwlSummons.AuthorizedRoom(context.Snapshot,account,run,before,nowUnixSeconds) is null)
                return Failure(LocalCommerceStatus.Rejected,"Dungeon account cargo requires an active owl summon",
                    commerce is LocalAccountCargoGoldCommand?(ushort)10:(ushort)4);
            ILocalCommerceCatalog repairCatalog=catalog;
            npcStage=LocalNpcPurchaseStage.SceneEligibility;
            if(commerce is LocalEquipmentRepairCommand && !rescuedMerchant && (quick||townRepair110||dungeonRoom is not null||townScene is not null))
            {
                repairCatalog=new LocalSceneRepairCatalog(catalog,account,run,dungeonRoom,quick,townScene,repairMerchant,summonedRoom is not null,oneClick||townRepair110);
                repairCatalog.RequireRepair(account.Selected!,ushort.MaxValue);
            }
            if(rescuedMerchant&&!deathCoin)
            {
                dungeonRoom=LocalOculusCommerceRules.RequireRoom(account,before,context.Snapshot.Get<LocalChannelState>(),
                    context.Snapshot.Get<LocalOculusState>(),run,recovery,
                    oculus??throw new InvalidDataException("Oculus merchant scene rules are unavailable"),_time.GetTimestamp(),_time.TimestampFrequency);
                if(commerce is LocalEquipmentRepairCommand)
                    repairCatalog=new LocalOculusRepairCatalog(catalog,account,before,context.Snapshot.Get<LocalChannelState>(),
                        context.Snapshot.Get<LocalOculusState>(),run,recovery,oculus,_time);
            }
            // Validate the current merchant before replay too: a cached transaction
            // cannot authorize another room, run or NPC with the same frame sequence.
            if(dungeonRoom is not null&&cashRoom is null&&commerce is not (LocalEquipmentRepairCommand or LocalInventoryDiscardCommand or LocalMagicSealCommand or LocalAccountCargoGoldCommand or LocalAccountCargoUpgradeCommand))
            {
                npcStage=LocalNpcPurchaseStage.MerchantEligibility;
                var (npc,shop)=commerce switch
                {LocalNpcBuyCommand buy=>(buy.Npc,buy.Shop),LocalSellCommand sale=>(sale.Npc,sale.Shop),
                    LocalDisassembleCommand {Npc:1000}=>(1000U,1000U),_=>throw new InvalidDataException("Dungeon commerce command is unsupported")};
                if(oculusScene&&!emergencyCubeShop&&npc!=oculus!.Get(context.Snapshot.Get<LocalOculusState>()!.Mode)!.Rules.ShopNpcId)
                    throw new InvalidDataException("Oculus merchant differs from this admitted mode's NPC resource");
                if(summonedRoom is not null)catalog.RequireSummonedDelilah(run!.Definition!,dungeonRoom);
                else catalog.RequireDungeonShop(account.Selected!,run!.Definition!,dungeonRoom,npc,shop);
            }
            string scene=challengeShop?.ReplayScene??(deathCoin?$"death-coin:{account.OwnerGuid:N}:{account.Epoch}:{account.Selected!.Id}:{run!.RunId:N}:{run.DeathCycle}"
                :dungeonRoom is null?$"town:{account.OwnerGuid:N}:{account.Epoch}:{account.Selected!.Id}:{townCharacter!.Town}:{townCharacter.Area}:{townScene?.TownIdentity}"
                :$"dungeon:{account.OwnerGuid:N}:{account.Epoch}:{account.Selected!.Id}:{run!.RunId:N}:{run.Definition!.Id}:{run.Definition.MazeIndex}:{dungeonRoom.X}:{dungeonRoom.Y}:{dungeonRoom.MapId}:{run.Definition.ResourceHash}");
            // Default ImmutableArray cannot be serialized. Reject malformed public commands before freezing their request.
            if(commerce is Client110RepurchaseCommand or LocalSellCommand {AllowClient110Lists:true})
                scene+=$":selection:{context.Snapshot.Get<LocalChannelState>()?.SelectionGeneration??0}";
            if(commerce is LocalCashPackageOpenCommand boxInput && (boxInput.Selections.IsDefault || boxInput.Selections.Length>255 || boxInput.Selections.Any(s=>s is null)
                    || boxInput.Candidates.IsDefault || boxInput.Candidates.Length>255
                    || boxInput.Candidates.Any(c=>c is null || c.Items.IsDefault || c.Attributes.IsDefault || c.Runes.IsDefault
                        || c.Items.Any(i=>i is null) || c.Attributes.Any(a=>a is null) || c.Runes.Any(r=>r is null)))
                || commerce is LocalAvatarBoxCommand avatarInput && (avatarInput.Choices.IsDefaultOrEmpty || avatarInput.Choices.Length>255 || avatarInput.Choices.Any(c=>c is null))
                || commerce is LocalSellCommand saleInput && (saleInput.Rows.IsDefault || saleInput.Rows.Any(r=>r is null))
                || commerce is LocalDisassembleCommand disInput && disInput.Slots.IsDefault
                || commerce is LocalInventoryDiscardCommand discardInput && (discardInput.State>1 || discardInput.Rows.IsDefault || discardInput.Rows.Length>64 || discardInput.Rows.Any(r=>r is null))
                || commerce is LocalMailClaimCommand claimInput && claimInput.Ids.IsDefault
                || commerce is LocalMailChangeCommand changeInput && changeInput.Ids.IsDefault
                || commerce is LocalCashBuyCommand cashInput && (cashInput.Commodities.IsDefaultOrEmpty || cashInput.Commodities.Length>255
                    || cashInput.Commodities.Any(id=>id is 0 or uint.MaxValue) || cashInput.Selections.IsDefault
                    || !cashInput.Selections.IsEmpty && (cashInput.Selections.Length!=cashInput.Commodities.Length
                        || cashInput.Selections.Where((row,i)=>row is null || row.Commodity!=cashInput.Commodities[i] || row.AvatarFlag>1).Any())))
                throw new InvalidDataException("Commerce batch is unavailable");
            // Native death-dialog C64 buys a revival coin SKU (100-cap: single countdown coin 100004; 110CN: any verified [coin] SKU).
            if(deathCoin && commerce is LocalCashBuyCommand deathCash && (deathCash.Lines.Length!=1
                || deathCash.Lines[0] is not {Ordinary:true,CouponTemplate:0,CouponSlot:0}
                || !deathCash.AllowAnyDeathRevivalCoinSku && deathCash.Lines[0].Commodity!=100004))
                throw new InvalidDataException("Death purchase requires the single countdown revival coin");
            DateTimeOffset seriaTime=default;
            if(commerce is LocalNpcBuyCommand {Npc:2,Shop:15,Template:LocalSeriaExchangeRules.Product})
            {
                seriaTime=clock?.Invoke()??DateTimeOffset.UtcNow;
                scene+=$":seria:{LocalCashPurchaseLimits.DayStart(seriaTime)}";
            }
            // State is the shared sender's resettable skip marker, not a second disposal identity.
            var replayCommand=commerce is LocalInventoryDiscardCommand discardReplay?discardReplay with {State=0}:commerce;
            string request=commerce is LocalSystemMailCommand or LocalGoldDebitCommand or LocalEndgameAdmissionCommand or LocalMailReadCommand?string.Empty:JsonSerializer.Serialize(replayCommand,commerce.GetType());
            if(commerce is not (LocalSystemMailCommand or LocalGoldDebitCommand or LocalEndgameAdmissionCommand or LocalMailReadCommand) && context.Snapshot.Get<LocalCommerceReplay>() is {} replay
                && replay.Scene==scene && replay.Request==request && replay.Revision==before.Revision && replay.AccountRevision==before.AccountRevision)
                return new("LocalCommerce",replay.Result with {Result=LocalCommerceStatus.Replayed,Account=account,Assets=before,Apply=true,Replay=replay});
            var character=account.Selected!;var nextCharacter=character;LocalAssetsSnapshot next=before;
            Client110RepurchaseLedger? repurchase=null;
            Client110RepurchaseEntry? returnedItem=null;
            LocalSeriaExchangeProof? seriaPurchase=null;
            LocalCashFreePurchaseProof? freePurchase=null;
            (long Start,long End)? cashWindow=null;
            LocalPremiumPurchase? premiumPurchase=null;
            LocalSkillStylePurchase? skillStylePurchase=null;
            LocalCommerceStatus status;ImmutableArray<(long Mail,long Claim)> claims=[];long mailId=0;bool refreshPets=false;
            var giftAttachments=ImmutableDictionary<uint,byte>.Empty;
            ImmutableArray<LocalGiftBoxReward> giftRewards=[];
            ImmutableArray<LocalAssetDebit> giftDebits=[];
            LocalContractGrantProof? contractGrant=null;
            LocalEpicBookSelection? epicBookSelection=null;
            LocalEpicBookMutationProof? epicBookMutation=null;
            uint consumedTicketId=0;ushort chargedFatigue=0;
            LocalItemTemplate Template(uint id)=>templates.Get(id)??throw new InvalidDataException("Ordinary item template is unavailable or needs a special detail owner");
            LocalAssetGrant Grant(uint id,uint count)
            {
                var t=Template(id);uint quality=t.Kind==LocalItemKind.Stackable?0u:(uint)RandomNumberGenerator.GetInt32(1,999999999);
                return new(t,count,new(quality,t.MaximumDurability));
            }
            switch(commerce)
            {
                case LocalAccountCargoGoldCommand goldTransfer:
                    next=LocalAccountCargoGoldRules.Plan(account,before,goldTransfer,catalog.AccountCargo??throw new InvalidDataException("Account cargo resource is unavailable"));
                    status=LocalCommerceStatus.AccountCargoGoldTransferred;break;
                case LocalAccountCargoUpgradeCommand cargo:
                    next=LocalAccountCargoUpgradeRules.Plan(account,before,cargo.Open,catalog.AccountCargo??throw new InvalidDataException("Account cargo resource is unavailable"));
                    status=LocalCommerceStatus.AccountCargoUpgraded;break;
                case LocalInventoryDiscardCommand discard:
                    next=LocalInventoryDiscardRules.PlanWithCharacter(account,before,discard,templates,out nextCharacter);status=LocalCommerceStatus.InventoryDiscarded;break;
                case LocalEquipmentRepairCommand repair:
                    next=LocalEquipmentRepairRules.Plan(account,before,repair,repairCatalog);status=LocalCommerceStatus.EquipmentRepaired;break;
                case LocalGoldExpansionCommand expansion:
                    if(before.Gold<LocalGoldExpansionRules.Cost)
                        return Failure(LocalCommerceStatus.Rejected,"Insufficient gold for gold expansion",1);
                    var expanded=LocalGoldExpansionRules.Plan(account,before,expansion.Stage);
                    nextCharacter=expanded.Character;next=expanded.Assets;status=LocalCommerceStatus.GoldExpanded;break;
                case LocalAvatarBoxCommand avatarBox:
                    openedBoxTemplate=LocalItemRules.All(before).SingleOrDefault(row=>row.Location==0 && row.Slot==avatarBox.Slot)?.Template.TemplateId
                        ??throw LocalGiftBoxRules.Reject(LocalGiftFailure.MissingSource,"Avatar box source slot is empty");
                    var avatarDefinition=avatars?.FindBox(openedBoxTemplate)
                        ??throw LocalGiftBoxRules.Reject(LocalGiftFailure.UnavailableReward,"Avatar box resources are unavailable");
                    nextCharacter=LocalAvatarBoxRules.Plan(account,before,avatarBox,avatarDefinition,clock?.Invoke()??DateTimeOffset.UtcNow,out next);
                    giftAttachments=avatarDefinition.Categories.Single(c=>c.Index==avatarBox.Category && c.Color==avatarBox.Color).Products
                        .Where(p=>avatarBox.Choices.Any(c=>c.TemplateId==p.Template.TemplateId)).ToImmutableDictionary(p=>p.Template.TemplateId,p=>p.AttachType);
                    status=LocalCommerceStatus.AvatarBoxOpened;break;
                case LocalMagicSealCommand unseal:
                    next=LocalMagicSealRules.Plan(account,before,unseal,templates as ILocalMagicSealCatalog
                        ??throw new InvalidDataException("Magic-seal resources are unavailable"));
                    status=LocalCommerceStatus.MagicSealRemoved;break;
                case LocalMagicSealChangeCommand change:
                    next=LocalMagicSealRules.PlanChange(account,before,change,templates as ILocalMagicSealCatalog
                        ??throw new InvalidDataException("Magic-seal resources are unavailable"));
                    status=LocalCommerceStatus.MagicSealChanged;break;
                case LocalCashPackageOpenCommand open:
                    var box=LocalItemRules.All(before).SingleOrDefault(row=>row.Location==0 && row.Slot==open.Slot)
                        ??throw LocalGiftBoxRules.Reject(LocalGiftFailure.MissingSource,"Cash package source slot is empty");
                    var openTime=clock?.Invoke()??DateTimeOffset.UtcNow;
                    openedBoxTemplate=box.Template.TemplateId;
                    if(open.OpenCount is 0 or >4096)throw LocalGiftBoxRules.Reject(LocalGiftFailure.Quantity,"Gift batch count exceeds its bounds");
                    if(open.OpenCount>1 && (open.RequestOpcode!=160 || !open.RandomRequest))
                        throw LocalGiftBoxRules.Reject(LocalGiftFailure.RequestType,"Gift batch request type is unsupported");
                    if(LocalContractRegistry.TryGet(box.Template.TemplateId,out _))
                    {
                        if(!open.Selections.IsEmpty || !open.Candidates.IsEmpty)
                            throw new InvalidDataException("Direct contract activation cannot accept choices");
                        (next,contractGrant)=LocalContractActivation.ActivateDirectSlot(account,before,open.Slot,open.OpenCount,openTime);
                        giftDebits=[new(box.InstanceId,open.OpenCount,box)];
                    }
                    else if(catalog.FindGiftBox(box.Template.TemplateId) is null && avatars?.FindBox(box.Template.TemplateId) is {} avatarGift)
                    {
                        if(open.RequestOpcode!=160 || open.RandomRequest)throw new InvalidDataException("Avatar gift requires its selection request");
                        var category=avatarGift.Categories.SingleOrDefault(c=>c.Index==open.Category && c.Color==open.Subcategory)
                            ??throw LocalGiftBoxRules.Reject(LocalGiftFailure.Selection,"Avatar gift category is unavailable");
                        var choices=LocalGiftBoxRules.ResolveChoices(open,avatarGift.SelectionCount==0?category.Products.Length:avatarGift.SelectionCount);
                        if(!choices.Runes.IsEmpty)throw new InvalidDataException("Avatar gift cannot accept talisman socket choices");
                        if(choices.Attributes.Any(a=>!choices.Items.Any(i=>i.TemplateId==a.TemplateId)))
                            throw new InvalidDataException("Avatar gift attribute is not selected");
                        var selected=choices.Items.Select(item=>new LocalAvatarBoxChoice(item.TemplateId,
                            choices.Attributes.SingleOrDefault(a=>a.TemplateId==item.TemplateId)?.Ability??(byte)0)).ToImmutableArray();
                        nextCharacter=LocalAvatarBoxRules.Plan(account,before,new(open.Sequence,open.Slot,open.Category,open.Subcategory,selected),avatarGift,openTime,out next);
                        giftAttachments=category.Products.Where(p=>selected.Any(c=>c.TemplateId==p.Template.TemplateId))
                            .ToImmutableDictionary(p=>p.Template.TemplateId,p=>p.AttachType);
                    }
                    else if((catalog.FindGiftBox(box.Template.TemplateId)??catalog.EnsureGiftBox(box.Template.TemplateId)) is {} gift)
                    {
                        if(open.RequestOpcode!=gift.RequestOpcode || open.RandomRequest!=gift.RandomUse)
                            throw LocalGiftBoxRules.Reject(LocalGiftFailure.RequestType,"Gift box request does not match its resource use type");
                        var choices=new LocalGiftBoxRequestChoices(open.Selections,[]);
                        if(!gift.RandomUse && gift.SelectionCount>=0)
                        {
                            var category=gift.Categories.SingleOrDefault(c=>c.Index==open.Category && c.SubIndex==open.Subcategory)
                                ??throw LocalGiftBoxRules.Reject(LocalGiftFailure.Selection,"Gift category is unavailable");
                            choices=LocalGiftBoxRules.ResolveChoices(open,gift.SelectionCount==0?category.Rewards.Length:gift.SelectionCount);
                        }
                        else if(!open.Candidates.IsEmpty)throw new InvalidDataException("Non-selection gift cannot accept choice vectors");
                        else if(!gift.RandomUse && gift.SelectionCount==-1 && !open.Selections.IsEmpty)
                        {
                            if(open.Selections.Select(s=>s.TemplateId).Distinct().Count()!=open.Selections.Length
                                || open.Selections.Any(s=>s.TemplateId is 0 or uint.MaxValue))
                                throw LocalGiftBoxRules.Reject(LocalGiftFailure.Selection,"Gift box choices are invalid");
                            choices=new LocalGiftBoxRequestChoices([],open.Selections
                                .Select(s=>new LocalGiftBoxAttributeSelection(s.TemplateId,s.Option)).ToImmutableArray());
                        }
                        var plan=LocalGiftBoxRules.Plan(account,before,open.Slot,choices.Items,gift,openTime,open.Category,open.Subcategory,choices.Attributes,runes:choices.Runes,openCount:open.OpenCount,growth110:growth110);
                        next=plan.Assets;nextCharacter=plan.Character;giftDebits=plan.Debits;giftRewards=plan.Rewards;
                        if(plan.Rewards is [{EpicPiece:true} piece])
                            epicBookSelection=new(open.Slot,open.Category,open.Subcategory,piece.TemplateId,openTime);
                        if(open.OpenCount>1)
                        {
                            // Audit a frozen source/revision operation. Network replay still uses
                            // the existing current-owner policy rather than a permanent frame sequence.
                            string receiptKey=$"gift-batch:v1:{box.InstanceId:N}:{before.Revision}";
                            var receipt=new LocalRewardReceipt(receiptKey,request,JsonSerializer.Serialize(new
                                {Source=box.Template.TemplateId,open.OpenCount,Rewards=plan.Rewards.Select(r=>new {r.TemplateId,r.Count,r.AttachType})}));
                            if(receipt.Result.Length>65536)throw new InvalidDataException("Gift batch complete receipt exceeds capacity");
                            next=LocalReceiptChanges.Add(next,receipt);
                        }
                        if(plan.Rewards.GroupBy(r=>r.TemplateId).Any(g=>g.Select(r=>r.AttachType).Distinct().Count()!=1))
                            throw new InvalidDataException("Gift reward identity has incompatible attachment variants");
                        giftAttachments=plan.Rewards.GroupBy(r=>r.TemplateId).ToImmutableDictionary(g=>g.Key,g=>g.First().AttachType);
                    }
                    else
                    {
                        if(open.RequestOpcode!=510)throw LocalGiftBoxRules.Reject(LocalGiftFailure.UnavailableReward,"Gift box definition is unavailable");
                        if(!open.Selections.IsEmpty || !open.Candidates.IsEmpty || open.RandomRequest)
                            throw new InvalidDataException("Fixed cash package cannot accept choices");
                        next=LocalCashPackageRules.Open(account,before,open.Slot,catalog.ResolvePackage(box.Template.TemplateId),openTime);
                    }
                    status=LocalCommerceStatus.PackageOpened;
                    if(contractGrant is null)
                        (next,contractGrant)=LocalContractActivation.ActivateNewInventoryContracts(before,next,openTime);
                    break;
                case LocalMailReadCommand:
                    _=LocalMailboxRules.Project(character.Gameplay.Mailbox);return new("LocalCommerce",new LocalCommerceOutcome(LocalCommerceStatus.MailRead,account,before));
                case LocalNpcBuyCommand {Npc:2,Shop:15,Template:LocalSeriaExchangeRules.Product} seria when catalog.SeriaExchange is not null:
                    if(dungeonRoom is not null||!town)throw new InvalidDataException("Seria exchange requires a ready town");
                    npcStage=LocalNpcPurchaseStage.PurchaseRules;
                    seriaPurchase=new(seria,seriaTime){TownScene=townScene};
                    next=LocalSeriaExchangeRules.Plan(account,before,seriaPurchase,catalog);status=LocalCommerceStatus.Bought;break;
                case LocalNpcBuyCommand buy:
                    // 时空石商店的 C21 会带上 0xFFFFFFFF 或上次打开的残留 ShopId，不能用它反推 NPC。
                    if(dungeonRoom is null&&challengeShop is null&&catalog.AllowsAccountCargoPurchaseMaterials
                        &&catalog.TradingSystemTrade?.Merchants.Contains(buy.Npc)!=true)
                    {
                        uint ownerNpc=catalog.ResolveShopOwnerNpc(buy.Shop);
                        if(ownerNpc!=0&&ownerNpc!=buy.Npc)buy=buy with {Npc=ownerNpc};
                    }
                    npcStage=LocalNpcPurchaseStage.ProductCatalog;
                    var offer=challengeShop is not null?LocalNpcPurchaseRules.Resolve(account,new(buy,clock?.Invoke()??DateTimeOffset.UtcNow,0){ChallengeShop=challengeShop},catalog)
                        :dungeonRoom is null?catalog.ResolveNpc(townCharacter!,buy.Npc,buy.Shop,buy.Template)
                        :summonedRoom is not null?catalog.ResolveSummonedDelilah(character,run!.Definition!,summonedRoom,buy.Template)
                        :catalog.ResolveDungeonNpc(character,run!.Definition!,dungeonRoom,buy.Npc,buy.Shop,buy.Template);
                    npcStage=LocalNpcPurchaseStage.PurchaseRules;
                    if(offer.Purchase is not null)
                        return await new LocalNpcPurchaseExecutor(store,catalog,clock).ExecuteAsync(account,before,buy,context,
                            ()=>npcStage=LocalNpcPurchaseStage.Prepare,token,dungeonRoom is null?null:run,challengeShop);
                    if(challengeShop is not null)throw new InvalidDataException("Challenge exchange requires its full material purchase definition");
                    uint count=offer.Equipment?buy.Count<=1?1u:throw new InvalidDataException("Equipment purchase requires one instance"):buy.Count;
                    if(count is <1 or >ushort.MaxValue)throw new InvalidDataException("NPC purchase amount outside native range");
                    long debit=checked((long)offer.UnitPrice*count);if(debit>before.Gold)throw new InvalidDataException("Insufficient gold");
                    if(dungeonRoom is not null && (!offer.Equipment && character.Level<Template(offer.TemplateId).MinimumLevel
                        || !LocalItemRules.PermitsJob(Template(offer.TemplateId),character.Job)))
                        throw new InvalidDataException("Dungeon product does not permit selected character");
                    LocalAssetGrant npcGrant;
                    if(offer.TemplateId is 490016725 or 490016727)
                    {
                        var product=Template(offer.TemplateId);
                        long expiry=new DateTimeOffset(2030,11,30,6,0,0,TimeSpan.FromHours(8)).ToUnixTimeSeconds();
                        if(dungeonRoom is not null||buy.Npc!=2||buy.Shop!=15||offer.UnitPrice!=1||offer.Equipment||offer.Materials.IsDefault||!offer.Materials.IsEmpty
                            ||product.Kind!=LocalItemKind.Stackable||(!product.PvfGiftItem&&product.ResourceExpiration is not null)
                            ||(product.ResourceExpiration is not null&&product.ResourceExpiration!=expiry)
                            ||product.RelativeLifetimeSeconds!=0||product.DailyDeletion||product.WeeklyDeletionDay is not null)
                            throw new InvalidDataException("DPL lifetime purchase requires its exact Seria product and acquisition policy");
                        npcGrant=product.PvfGiftItem?LocalGiftBoxRules.Grant(product,count,clock?.Invoke()??DateTimeOffset.UtcNow):Grant(offer.TemplateId,count);
                    }
                    else if(offer.TemplateId is 10312870 or 10313330 or 10313331 or 10313949
                        or 490015880 or 490015881 or 490015882 or 490015883)
                    {
                        var product=Template(offer.TemplateId);bool normal=offer.TemplateId is 10312870 or 10313330 or 10313331 or 10313949;
                        if(dungeonRoom is null||buy.Template!=offer.TemplateId||offer.Equipment
                            ||buy.Npc!=(normal?100000277u:400001123u)||buy.Shop!=(normal?100000075u:400000105u)
                            ||(normal?run!.Definition!.Id is not (100000007 or 100002669):run!.Definition!.Id!=400000389)
                            ||offer.Materials.IsDefault||!offer.Materials.IsEmpty||!product.PvfGiftItem
                            ||product.Kind!=LocalItemKind.Stackable||product.WeeklyDeletionDay!=4
                            ||product.DailyDeletion||product.RelativeLifetimeSeconds!=0)
                            throw new InvalidDataException("Oculus recovery purchase requires its exact dungeon merchant and deletion policy");
                        npcGrant=LocalGiftBoxRules.Grant(product,count,clock?.Invoke()??DateTimeOffset.UtcNow);
                    }
                    else npcGrant=Grant(offer.TemplateId,count);
                    next=LocalAssetMutations.PlanPurchase(account,before,PurchaseMaterials(before,offer,count,nowUnixSeconds,catalog.AllowsAccountCargoPurchaseMaterials),[npcGrant],new(Gold:-debit));
                    (next,contractGrant)=LocalContractActivation.ActivateNewInventoryContracts(before,next,clock?.Invoke()??DateTimeOffset.UtcNow);
                    status=LocalCommerceStatus.Bought;break;
                case LocalCashBuyCommand cash:
                    var purchaseTime=requestTime;
                    var cashLines=cash.Lines;
                    var ordinaryLines=cashLines.Where(row=>row.Ordinary).ToImmutableArray();
                    var cashOffers=ordinaryLines.Select(row=>catalog.ResolveCash(character,row.Commodity,row.CouponTemplate)).ToImmutableArray();
                    if(deathCoin && (cashOffers[0] is not {RevivalCoins:true,TemplateId:1}
                        || cashOffers[0].Count==0
                        || !cash.AllowAnyDeathRevivalCoinSku && cashOffers[0].Count!=1))
                        throw new InvalidDataException("Countdown product is not a single revival coin");
                    if(cashOffers.Where((offer,i)=>offer.Commodity!=ordinaryLines[i].Commodity || offer.Count==0
                        ||!offer.MileageOnly&&!offer.NativeFreePointOnly&&(offer.Cera==0&&offer.Gold==0||offer.Cera!=0&&offer.Gold!=0)).Any())
                        throw new InvalidDataException("Cash catalog offer differs from requested cart identity or quantity");
                    foreach(var paymentOffer in cashOffers)LocalCashPaymentRules.RequireOffer(paymentOffer);
                    if(cashLines.Any(row=>!row.Ordinary&&(row.CouponTemplate!=0||row.CouponSlot!=0)))
                        throw new InvalidDataException("Avatar coupon purchase requires its own verified product qualification");
                    var couponDebits=LocalCashCouponRules.Debits(account,before,ordinaryLines,cashOffers,purchaseTime);
                    foreach(var cashOffer in cashOffers)LocalCashOwnedItems.RequirePurchase(before,cashOffer);
                    if(cashOffers.Any(offer=>offer.Premium is not null||offer.BattlePass is not null||offer.CharacterSlot is not null||offer.FestivalBonus is not null||offer.MileageOnly
                        ||catalog.PurchaseMileage(offer.Commodity,offer.Cera)>0)||cashLines.Any(line=>!line.Ordinary&&line.AvatarFlag==0
                            &&catalog.PurchaseMileage(line.Commodity,(avatars??throw new InvalidDataException("Avatar cash quote is unavailable"))
                                .Resolve(character,line.Commodity,line.AvatarFlag,line.AbilityId,line.PurchaseModel).Cera)>0))
                        premiumPurchase=new(cashLines,purchaseTime);
                    if(cashOffers.Any(offer=>offer.TargetAvatarExpansion!=0))
                    {
                        if(cashLines.Length!=1)throw new InvalidDataException("Avatar capacity requires its single next-stage purchase");
                        if(before.Cera<cashOffers[0].Cera)return Failure(LocalCommerceStatus.Rejected,"Insufficient CERA",11);
                        var avatarCapacity=LocalCashAvatarCapacityRules.PlanPurchase(account,before,cashOffers[0]);
                        nextCharacter=avatarCapacity.Character;next=LocalCashCartRules.ApplyMileageAward(before,avatarCapacity.Assets,cashOffers[0],catalog);status=LocalCommerceStatus.CashBought;break;
                    }
                    for(int i=0;i<cashOffers.Length;i++)if(cashOffers[i].NameTag is {} nameTag)
                    {
                        // Native 02C00930 / 02C00AA1 excludes visual kind17 from the shopping basket.
                        if(cashLines.Length!=1)throw new InvalidDataException("Name tags require a single immediate purchase");
                        var line=ordinaryLines[i];var nameTagOffer=cashOffers[i];
                        if(line.PurchaseModel is not (0 or 255) || nameTagOffer.TemplateId!=nameTag.Template.TemplateId || nameTagOffer.Commodity!=nameTag.Commodity
                            || nameTagOffer.Cera!=nameTag.Cera || nameTagOffer.Count!=1 || nameTagOffer.BonusItems.Length!=0 || nameTagOffer.RevivalCoins
                            || nameTagOffer.PetTemplate is not null || nameTagOffer.AccountRestriction!=0 || nameTagOffer.CharacterRestriction!=0)
                            throw new InvalidDataException("Name tag purchase differs from its native visual row");
                        LocalCashNameTagRules.RequireBuyer(character,nameTag);
                    }
                    if(cashOffers.Any(offer=>offer.TargetAccountCargoCapacity!=0))
                    {
                        if(cashLines.Length!=1)throw new InvalidDataException("Account cargo expansion requires its single next-stage purchase");
                        if(before.Cera<cashOffers[0].Cera)return Failure(LocalCommerceStatus.Rejected,"Insufficient CERA",11);
                        next=LocalCashCartRules.ApplyMileageAward(before,LocalCashAccountCargoRules.PlanPurchase(account,before,cashOffers[0]),cashOffers[0],catalog);status=LocalCommerceStatus.CashBought;break;
                    }
                    if(cashOffers.Any(offer=>offer.TargetPersonalCargoCapacity!=0))
                    {
                        if(cashLines.Length!=1)throw new InvalidDataException("Personal cargo expansion requires its single next-stage purchase");
                        if(before.Cera<cashOffers[0].Cera)return Failure(LocalCommerceStatus.Rejected,"Insufficient CERA",11);
                        next=LocalCashCartRules.ApplyMileageAward(before,LocalCashCargoRules.PlanPurchase(account,before,cashOffers[0]),cashOffers[0],catalog);status=LocalCommerceStatus.CashBought;break;
                    }
                    if(cashOffers.Any(offer=>offer.TargetExtendedPersonalCargoCapacity!=0))
                    {
                        if(cashLines.Length!=1)throw new InvalidDataException("Extended personal cargo expansion requires its single next-stage purchase");
                        if(before.Cera<cashOffers[0].Cera)return Failure(LocalCommerceStatus.Rejected,"Insufficient CERA",11);
                        next=LocalCashCartRules.ApplyMileageAward(before,LocalCashCargoRules.PlanExtendedPurchase(account,before,cashOffers[0]),cashOffers[0],catalog);status=LocalCommerceStatus.CashBought;break;
                    }
                    if(cashOffers.Any(offer=>offer.TargetBagExpansion!=0))
                    {
                        if(cashLines.Length!=1)throw new InvalidDataException("Inventory expansion requires its single-stage purchase");
                        var cashOffer=cashOffers[0];
                        if(before.Cera<cashOffer.Cera)return Failure(LocalCommerceStatus.Rejected,"Insufficient CERA",11);
                        next=LocalCashCartRules.ApplyMileageAward(before,LocalInventoryExpansionRules.PlanPurchase(account,before,cashOffer),cashOffer,catalog);status=LocalCommerceStatus.CashBought;break;
                    }
                    var cartPlan=LocalCashCartRules.Plan(account,before,cashLines,purchaseTime,catalog,templates,avatars,skills:skills);
                    cashWindow=cartPlan.CommitWindow;
                    next=cartPlan.Assets;nextCharacter=cartPlan.Character;refreshPets=cartPlan.RefreshPets;
                    contractGrant=cartPlan.ContractGrant;
                    if(cashOffers.Any(offer=>offer.SkillStyle is not null))
                        skillStylePurchase=new(cashLines,purchaseTime,cartPlan.QualitySeeds);
                    if(premiumPurchase is not null)premiumPurchase=premiumPurchase with {QualitySeeds=cartPlan.QualitySeeds};
                    if(next.Cera==before.Cera&&!cashOffers.Any(offer=>offer.MileageOnly)&&!LocalItemRules.SameCashPurchases(before,next))
                        freePurchase=new(cashLines,purchaseTime);
                    status=LocalCommerceStatus.CashBought;break;
                case Client110RepurchaseCommand buyback:
                {
                    if(!town||buyback.IsNew==false||buyback.Position is {} pos&&(pos<0||unchecked((ushort)pos)!=buyback.Sequence))
                        return Failure(LocalCommerceStatus.Rejected,"Invalid repurchase request",3);
                    var ledger=Client110RepurchaseLedger.Current(context.Snapshot,account);
                    if(buyback.Index>=ledger.Entries.Length)return Failure(LocalCommerceStatus.Rejected,"Repurchase slot absent",3);
                    var entry=ledger.Entries[buyback.Index];
                    if(entry.Npc!=buyback.Npc&&(entry.Npc!=0||catalog.ResolveShopOwnerNpc(entry.Shop)!=buyback.Npc))
                        return Failure(LocalCommerceStatus.Rejected,"Repurchase merchant changed",3);
                    catalog.RequireSale(townCharacter!,buyback.Npc,entry.Shop);
                    var sold=entry.Sold;
                    if(LocalFixedExpirationPolicy.IsExpired(sold,nowUnixSeconds))
                        return Failure(LocalCommerceStatus.Rejected,"Repurchase item expired",3);
                    if(before.Gold<entry.Price)return Failure(LocalCommerceStatus.Rejected,"Insufficient gold",7);
                    next=Client110RepurchaseLedger.PlanReturn(account,before,entry);
                    repurchase=ledger.Remove(account,buyback.Index);
                    returnedItem=entry;
                    status=LocalCommerceStatus.Bought;
                    break;
                }
                case LocalSellCommand sale:
                    if(traceMerchant && dungeonRoom is null)
                    {
                        var exchange=await new LocalNpcPurchaseExecutor(store,catalog,clock)
                            .TrySellValorTraceAsync(account,before,sale,context,token);
                        if(exchange is not null)return exchange;
                        if(LocalDungeonCommerceRules.LostLandShopNpc(sale.Shop)!=0)
                            throw new InvalidDataException("A residual Lost Land shop cannot authorize an ordinary town sale");
                    }
                    else if(tradingMerchant && dungeonRoom is null)
                    {
                        // [impossible contents] ban redeemitem：收购不写回购记录；
                        // 非时空石物品放行至普通商店出售（如南瓜球普通商店 268），时空石本体在普通分支仍被显式拦截。
                        var exchange=await new LocalNpcPurchaseExecutor(store,catalog,clock)
                            .TrySellTradingSystemAsync(account,before,sale,context,token);
                        if(exchange is not null)return exchange;
                        if(LocalDungeonCommerceRules.LostLandShopNpc(sale.Shop)!=0)
                            throw new InvalidDataException("A residual Lost Land shop cannot authorize an ordinary town sale");
                    }
                    else if(catalog.ValorTraceTrade?.IsGoldExchange(before,sale)==true)
                        throw new InvalidDataException("Valor trace gold exchange requires a ready town");
                    else if(catalog.TradingSystemTrade?.IsGoldSale(before,sale)==true)
                        throw new InvalidDataException("110CN trading system sale requires a ready town");
                    if(dungeonRoom is null)catalog.RequireSale(townCharacter!,sale.Npc,sale.Shop);
                    if(sale.AllowClient110Lists&&town)
                    {
                        if(sale.NativeRequestIsNew==false)return Failure(LocalCommerceStatus.Rejected,"Stale sale");
                        repurchase=Client110RepurchaseLedger.Current(context.Snapshot,account);
                    }
                    if(sale.Rows.IsDefault || sale.Rows.Length is <1 or >255 || sale.Rows.Select(r=>(r.List,r.Slot)).Distinct().Count()!=sale.Rows.Length)throw new InvalidDataException("Sale sources invalid or repeated");
                    var debits=ImmutableArray.CreateBuilder<LocalAssetDebit>();long credit=0;
                    var specialItems=nextCharacter.Gameplay.SpecialAssets.Items;
                    bool specialChanged=false;
                    foreach(var line in sale.Rows)
                    {
                        if(line.Count==0)throw new InvalidDataException("Sale requires positive quantity");
                        if(line.List==0)
                        {
                            var row=LocalItemRules.All(before).SingleOrDefault(a=>a.Location==0 && a.Slot==line.Slot)??throw new InvalidDataException("Sale source is absent");
                            if(!LocalItemQuickSlots.OpenInventory(row,before))
                                throw new InvalidDataException("Sale source slot is not open");
                            if(catalog.ValorTraceTrade?.GoldPrices.ContainsKey(row.Template.TemplateId) == true)
                                throw new InvalidDataException("Valor trace material cannot be sold as an ordinary item");
                            // 时空石商店专属物没有 [price]，普通出售会按 0 金币吞掉材料。
                            if(catalog.TradingSystemTrade?.IsOwned(row.Template.TemplateId) == true)
                                throw new InvalidDataException("110CN trading system item cannot be sold as an ordinary item");
                            if(line.Count>row.Count || row.Template.Kind!=LocalItemKind.Stackable && line.Count!=1)throw new InvalidDataException("Sale amount exceeds source quantity");
                            long linePrice=checked((long)catalog.SalePrice(row)*line.Count);
                            credit=checked(credit+linePrice);debits.Add(new(row.InstanceId,line.Count,row));
                            repurchase=repurchase?.Add(account,sale,row,line.Count,linePrice);
                        }
                        else if(sale.AllowClient110Lists && line.List==7 && line.Slot is >=160 and <=215)
                        {
                            // 110CN 宠物装备存放在 SpecialAssets (location=7, slot 160..215)
                            var artifact=specialItems.SingleOrDefault(a=>a.Location==7 && a.Slot==line.Slot && a.Template.Kind==LocalSpecialItemKind.PetArtifact)
                                ??throw new InvalidDataException("Sale source is absent");
                            if(line.Count!=1)throw new InvalidDataException("Sale amount exceeds source quantity");
                            if(artifact.Attributes.Locked)throw new InvalidDataException("Locked item cannot be sold");
                            credit=checked(credit+(long)catalog.SalePrice(artifact.Template.TemplateId));
                            specialItems=specialItems.Remove(artifact);
                            specialChanged=true;
                        }
                        else if(sale.AllowClient110Lists && line.List==7 && line.Slot is >=216 and <=271)
                        {
                            // 110CN 宠物消耗品存放在 LocalAssetsSnapshot (location=7, slot 216..271)
                            var row=LocalItemRules.All(before).SingleOrDefault(a=>a.Location==7 && a.Slot==line.Slot)??throw new InvalidDataException("Sale source is absent");
                            if(line.Count>row.Count || row.Template.Kind!=LocalItemKind.Stackable && line.Count!=1)throw new InvalidDataException("Sale amount exceeds source quantity");
                            credit=checked(credit+(long)catalog.SalePrice(row)*line.Count);debits.Add(new(row.InstanceId,line.Count,row));
                        }
                        else
                        {
                            throw new InvalidDataException("Sale requires ordinary inventory");
                        }
                    }
                    if(specialChanged)
                    {
                        var updatedSpecial=nextCharacter.Gameplay.SpecialAssets with {Items=specialItems};
                        LocalSpecialAssetsRules.Validate(updatedSpecial);
                        nextCharacter=nextCharacter with {Gameplay=nextCharacter.Gameplay with {SpecialAssets=updatedSpecial}};
                    }
                    next=LocalAssetMutations.PlanChange(account,before,debits.ToImmutable(),[],new(Gold:credit),nextCharacter:specialChanged?nextCharacter:null);status=LocalCommerceStatus.Sold;break;
                case LocalDisassembleCommand dis:
                    catalog.RequireDisassembly(townCharacter!,dis.Npc);
                    bool petArtifacts=dis.AllowClient110PetArtifacts && dis.List==7;
                    if((dis.List!=0 && !petArtifacts) || dis.Tool!=ushort.MaxValue || dis.Slots.IsDefaultOrEmpty
                        || dis.Slots.Length>56 || dis.Slots.Distinct().Count()!=dis.Slots.Length)
                        throw new InvalidDataException("Unsupported NPC disassembly list/tool/source");
                    var consumes=ImmutableArray.CreateBuilder<LocalAssetDebit>();var rewards=new Dictionary<uint,uint>();
                    var pieceCredits=ImmutableArray.CreateBuilder<LocalEpicDisassemblyCredit>();
                    if(petArtifacts)
                    {
                        var special=character.Gameplay.SpecialAssets;
                        LocalSpecialAssetsRules.Validate(special);
                        var remaining=special.Items.ToBuilder();
                        var (_,first,last)=LocalSpecialAssetsRules.Bag(LocalSpecialItemKind.PetArtifact);
                        long now=(clock?.Invoke()??DateTimeOffset.UtcNow).ToUnixTimeSeconds();
                        foreach(ushort slot in dis.Slots)
                        {
                            if(slot<first || slot>last)
                                throw new InvalidDataException("Pet equipment disassembly source slot is invalid");
                            var row=special.Items.SingleOrDefault(item=>item.Location==7 && item.Slot==slot
                                && item.Template.Kind==LocalSpecialItemKind.PetArtifact)
                                ??throw new InvalidDataException("Pet equipment disassembly source is absent");
                            if(row.Attributes.Locked || row.Attributes.DisjointRestricted || row.Attributes.Amalgamation is not null
                                || LocalFixedExpirationPolicy.IsExpired(row,now))
                                throw new InvalidDataException("Pet equipment disassembly source is locked, expired or restricted");
                            var product=catalog.PetArtifactDisassemblyRewards(row.Template);
                            if(product.Count==0 || product.Any(reward=>reward.Key==0 || reward.Value==0))
                                throw new InvalidDataException("Pet equipment disassembly reward pool is invalid");
                            foreach(var reward in product)
                                rewards[reward.Key]=checked(rewards.GetValueOrDefault(reward.Key)+reward.Value);
                            remaining.Remove(row);
                        }
                        nextCharacter=character with {Gameplay=character.Gameplay with
                            {SpecialAssets=special with {Items=remaining.ToImmutable()}}};
                        next=PlanDisassembly();
                        status=LocalCommerceStatus.Disassembled;
                        break;
                    }
                    foreach(ushort slot in dis.Slots)
                    {
                        disassemblySource=null;
                        var row=LocalItemRules.All(before).SingleOrDefault(a=>a.Location==0 && a.Slot==slot)??throw new InvalidDataException("Disassembly source is absent");
                        disassemblySource=LocalDisassemblySource.From(row);
                        if(!LocalItemQuickSlots.OpenInventory(row,before))
                            throw new InvalidDataException("Disassembly equipment slot is not open");
                        if(row.Attributes.DisjointRestricted)throw new InvalidDataException("Acquired equipment forbids disassembly");
                        if(row.Attributes.Amalgamation is not null)throw new InvalidDataException("Fused equipment must be separated before disassembly");
                        bool machine=dis.Assistant is not null && row.Attributes.HasUnidentifiedAmplification;
                        if(slot is <9 or >64 || row.Count!=1 || row.Template.Kind==LocalItemKind.Stackable
                            || (!machine && !disassemblySource.SupportedUpgrade()))
                            throw new InvalidDataException("Disassembly equipment upgrade state is unsupported");
                        if(!machine && !disassemblySource.MatchesCore())
                            throw new InvalidDataException("Disassembly equipment upgrade core is inconsistent");
                        var products=machine
                            ?LocalExpertJobDisassemblyOperations.AssistantProducts(row,salvageExpert,catalog,Random.Shared,nowUnixSeconds)
                            :catalog.NpcDisassemblyRewards(row.Template.TemplateId);
                        products=LocalMistGearRules.DisassemblyProducts(row,products);
                        if(products.ContainsKey(LocalMistGearRules.MistGearPartTemplateId))
                            growth110?.PrepareStackableTemplate(LocalMistGearRules.MistGearPartTemplateId);
                        consumes.Add(new(row.InstanceId,1,row));
                        if(dis.Assistant is null&&epicPieces?.ByEquipment(row.Template.TemplateId) is {} piece)
                        {
                            var range=epicPieces.DisassemblyRange;
                            if(range.Minimum<=0||range.Maximum<range.Minimum||range.Maximum==int.MaxValue)throw new InvalidDataException("Native epic piece range is unavailable");
                            int quantity=RandomNumberGenerator.GetInt32(range.Minimum,checked(range.Maximum+1));
                            pieceCredits.Add(new(row.InstanceId,piece.PieceId,quantity));
                        }
                        foreach(var reward in products)rewards[reward.Key]=checked(rewards.GetValueOrDefault(reward.Key)+reward.Value);
                        var collectedGameplay=LocalCustomOptionCollectionRules.CollectFromCustomEquipment(nextCharacter.Gameplay,row,growth110);
                        if(!ReferenceEquals(collectedGameplay,nextCharacter.Gameplay))
                            nextCharacter=nextCharacter with {Gameplay=collectedGameplay};
                    }
                    disassemblySource=null; // Capacity or transaction failures apply to the complete batch.
                    next=PlanDisassembly();
                    if(pieceCredits.Count!=0)
                    {
                        var delta=pieceCredits.GroupBy(x=>x.Piece).ToImmutableDictionary(g=>g.Key,g=>g.Sum(x=>x.Amount));
                        next=LocalEpicBookRules.Apply(next,delta,epicPieces!);
                        var prior=LocalItemRules.All(before).ToDictionary(row=>row.InstanceId,row=>row.Count);
                        LocalEpicBookRules.RequireDisassemblyRewardCapacity(LocalItemRules.All(next).Count(row=>row.Location==LocalItemRules.BagLocation(row.Template)&&row.Count>prior.GetValueOrDefault(row.InstanceId)),delta.Count);
                        epicBookMutation=new LocalEpicBookDisassemblyProof(dis,nextCharacter,next,pieceCredits.ToImmutable(),epicPieces!,catalog,townScene);
                    }
                    status=LocalCommerceStatus.Disassembled;
                    break;

                    LocalAssetsSnapshot PlanDisassembly()
                    {
                        if(rewards.Count==0 || rewards.Keys.Any(id=>Template(id).Kind!=LocalItemKind.Stackable))
                            throw new InvalidDataException("Disassembly reward pool is invalid");
                        var planned=LocalAssetMutations.PlanChange(account,before,consumes.ToImmutable(),
                            rewards.Select(r=>Grant(r.Key,r.Value)).ToImmutableArray(),new(),nextCharacter:nextCharacter);
                        if(petArtifacts)
                        {
                            var prior=LocalItemRules.All(before).ToDictionary(row=>row.InstanceId,row=>row.Count);
                            if(LocalItemRules.All(planned).Count(row=>row.Location==LocalItemRules.BagLocation(row.Template)
                                && row.Count>prior.GetValueOrDefault(row.InstanceId))>byte.MaxValue)
                                throw new InvalidDataException("Pet equipment disassembly exceeds ACK26 reward capacity");
                        }
                        return planned;
                    }
                case LocalMailClaimCommand claim:
                    var transferPlan=LocalMailboxRules.ClaimIntoInventory(account,before,claim.Ids);var claimPlan=transferPlan.Claim;
                    next=transferPlan.Assets;
                    (next,contractGrant)=LocalContractActivation.ActivateNewInventoryContracts(before,next,clock?.Invoke()??DateTimeOffset.UtcNow);
                    nextCharacter=character with {Gameplay=character.Gameplay with {Mailbox=claimPlan.Mailbox}};claims=claimPlan.Claims;status=LocalCommerceStatus.MailClaimed;break;
                case LocalMailChangeCommand change:
                    var mailbox=LocalMailboxRules.Change(character.Gameplay.Mailbox,change.Ids,change.State);
                    nextCharacter=character with {Gameplay=character.Gameplay with {Mailbox=mailbox}};status=LocalCommerceStatus.MailChanged;break;
                case LocalSystemMailCommand delivery:
                    if(!delivery.PreferDirectBag)
                    {
                        var delivered=LocalMailboxRules.Deliver(character.Id,character.Gameplay.Mailbox,delivery.DeliveryKey,delivery.Draft,delivery.Created);mailId=delivered.MailId;
                        if(!delivered.Created)return new("LocalCommerce",new LocalCommerceOutcome(LocalCommerceStatus.MailDelivered,account,before,MailId:mailId));
                        nextCharacter=character with {Gameplay=character.Gameplay with {Mailbox=delivered.Next}};status=LocalCommerceStatus.MailDelivered;break;
                    }
                    if(string.IsNullOrWhiteSpace(delivery.DeliveryKey)||delivery.DeliveryKey.Length>200
                        ||delivery.DeliveryKey!=delivery.DeliveryKey.Trim()||delivery.DeliveryKey.Any(char.IsControl)
                        ||delivery.Draft.Attachments.IsDefault||delivery.Draft.Attachments.Length>100)
                        throw new InvalidDataException("Direct reward identity or attachment capacity is invalid");
                    string directReceiptKey=$"direct-reward:{delivery.DeliveryKey}";
                    if(before.Receipts.ContainsKey(directReceiptKey)
                        ||character.Gameplay.Mailbox.DeliveryReceipts.ContainsKey(delivery.DeliveryKey))
                        return new("LocalCommerce",new LocalCommerceOutcome(LocalCommerceStatus.MailDelivered,account,before,MailId:0));
                    var currentAssets=before;
                    var overflowAttachments=ImmutableArray.CreateBuilder<LocalAssetGrant>();
                    foreach(var grant in delivery.Draft.Attachments)
                    {
                        try
                        {
                            var candidate=LocalAssetMutations.PlanChange(account,currentAssets,[],[grant],new(),nextCharacter:nextCharacter);
                            LocalAssetCarryingRules.ValidateTransition(account,before,candidate,nextCharacter);
                            currentAssets=candidate;
                        }
                        catch(InvalidDataException){overflowAttachments.Add(grant);}
                        catch(OverflowException){overflowAttachments.Add(grant);}
                    }
                    uint overflowGold=0;
                    if(delivery.Draft.Gold>0)
                    {
                        try
                        {
                            var candidate=LocalAssetMutations.PlanChange(account,currentAssets,[],[],new(Gold:delivery.Draft.Gold),nextCharacter:nextCharacter);
                            LocalAssetCarryingRules.ValidateTransition(account,before,candidate,nextCharacter);
                            currentAssets=candidate;
                        }
                        catch(InvalidDataException){overflowGold=delivery.Draft.Gold;}
                        catch(OverflowException){overflowGold=delivery.Draft.Gold;}
                    }
                    if(overflowAttachments.Count>0||overflowGold>0)
                    {
                        var overflowDraft=delivery.Draft with {Gold=overflowGold,Attachments=overflowAttachments.ToImmutable()};
                        var delivered=LocalMailboxRules.Deliver(character.Id,character.Gameplay.Mailbox,delivery.DeliveryKey,overflowDraft,delivery.Created);
                        mailId=delivered.MailId;
                        if(delivered.Created)nextCharacter=character with {Gameplay=character.Gameplay with {Mailbox=delivered.Next}};
                    }
                    (currentAssets,contractGrant)=LocalContractActivation.ActivateNewInventoryContracts(before,currentAssets,clock?.Invoke()??DateTimeOffset.UtcNow);
                    if(!LocalItemRules.SameAssets(before,currentAssets)||mailId==0)
                        currentAssets=LocalReceiptChanges.Add(currentAssets,new(directReceiptKey,"{}","{}"));
                    next=currentAssets;status=LocalCommerceStatus.MailDelivered;break;
                case LocalGoldDebitCommand goldDebit:
                    if(string.IsNullOrWhiteSpace(goldDebit.DeliveryKey)||goldDebit.DeliveryKey.Length>200
                        ||goldDebit.DeliveryKey!=goldDebit.DeliveryKey.Trim()||goldDebit.DeliveryKey.Any(char.IsControl))
                        throw new InvalidDataException("Gold debit identity is invalid");
                    if(goldDebit.Amount==0)
                        return new("LocalCommerce",new LocalCommerceOutcome(LocalCommerceStatus.GoldDebited,account,before));
                    string debitKey=GoldDebitReceiptKey(goldDebit.DeliveryKey);
                    if(before.Receipts.ContainsKey(debitKey))
                        return new("LocalCommerce",new LocalCommerceOutcome(LocalCommerceStatus.GoldDebited,account,before));
                    if(before.Gold<goldDebit.Amount)
                        return Failure(LocalCommerceStatus.Rejected,"Insufficient gold",18);
                    next=LocalAssetMutations.PlanChange(account,before,[],[],new(Gold:-(long)goldDebit.Amount),nextCharacter:nextCharacter);
                    next=LocalReceiptChanges.Add(next,new(debitKey,"{}","{}"));
                    status=LocalCommerceStatus.GoldDebited;break;
                case LocalEndgameAdmissionCommand admission:
                    var cost=LocalEndgameAdmissionRules.Plan(account,before,admission,clock?.Invoke()??DateTimeOffset.UtcNow);
                    if(cost.Error!=0)return Failure(LocalCommerceStatus.Rejected,cost.Reason,cost.Error);
                    if(cost.Replay)return new("LocalCommerce",new LocalCommerceOutcome(LocalCommerceStatus.EndgameAdmitted,account,before));
                    nextCharacter=cost.Character;next=cost.Assets;
                    consumedTicketId=cost.ConsumedTicketId;chargedFatigue=cost.ChargedFatigue;
                    status=LocalCommerceStatus.EndgameAdmitted;break;
                default:throw new InvalidDataException("Commerce operation is unsupported");
            }
            if(LocalItemRules.SameAssets(before,next) && LocalItemRules.SameProfile(character.Gameplay,nextCharacter.Gameplay))
                return new("LocalCommerce",new LocalCommerceOutcome(status,account,before,Claims:claims,MailId:mailId));
            npcStage=LocalNpcPurchaseStage.Prepare;
            LocalInventoryAction? inventoryAction=status switch
            {
                LocalCommerceStatus.InventoryDiscarded=>LocalInventoryAction.Discard,
                LocalCommerceStatus.Sold=>LocalInventoryAction.Sell,
                LocalCommerceStatus.Disassembled=>LocalInventoryAction.Disassemble,
                _=>null
            };
            var write=commerce is LocalAccountCargoGoldCommand goldTransferCommand
                ?await store.PrepareAccountCargoGoldAsync(account,before,next,goldTransferCommand,catalog,token,townScene)
                :commerce is LocalAccountCargoUpgradeCommand cargoUpgrade
                ?await store.PrepareAccountCargoUpgradeAsync(account,before,next,cargoUpgrade.Open,catalog,token,townScene)
                :skillStylePurchase is not null
                ?await store.PrepareSkillStyleCartAsync(account,before,nextCharacter,next,skillStylePurchase,catalog,templates,avatars,skills!,token)
                :premiumPurchase is not null
                ?await store.PreparePremiumCartAsync(account,before,nextCharacter,next,premiumPurchase,catalog,templates,avatars,token)
                :seriaPurchase is not null
                ?await store.PrepareSeriaExchangeAsync(account,before,next,seriaPurchase,catalog,token)
                :freePurchase is not null
                ?await store.PrepareFreeCashPurchaseAsync(account,before,nextCharacter,next,freePurchase,catalog,templates,token)
                :commerce is LocalEquipmentRepairCommand
                ?await store.PrepareEquipmentRepairAsync(account,before,next,repairCatalog,token,townScene)
                :epicBookMutation is not null
                ?await store.PrepareEpicBookMutationAsync(account,before,epicBookMutation,token,townScene)
                :epicBookSelection is not null
                ?await store.PrepareEpicBookSelectionAsync(account,before,nextCharacter,next,epicBookSelection,catalog,townScene,token)
                :contractGrant is not null
                ?await store.PrepareContractGrantAsync(account,before,nextCharacter,next,contractGrant,token)
                :inventoryAction is {} action
                ?await store.PrepareInventoryChangeAsync(account,before,nextCharacter,next,action,townScene,token)
                :townScene is not null?await store.PrepareTownSceneGameplayChangeAsync(account,before,nextCharacter,next,townScene,token)
                :await store.PrepareGameplayChangeAsync(account,before,nextCharacter,next,token);
            try{return new("LocalCommerce",Prepared:new Prepared(write,account,before,nextCharacter,next,status,claims,mailId,
                commerce is LocalSystemMailCommand or LocalGoldDebitCommand or LocalEndgameAdmissionCommand?null:request,scene,refreshPets,openedBoxTemplate,giftAttachments,giftRewards,giftDebits,seriaPurchase,
                cashWindow is null&&returnedItem is null?clock:clock??_time.GetUtcNow,catalog,consumedTicketId,chargedFatigue,cashWindow,repurchase,returnedItem));}catch{write.Dispose();throw;}
        }
        catch(LocalEntryLeaseException){return Failure(LocalCommerceStatus.LeaseLost);}
        catch(LocalEntryPersistenceException ex){return Failure(LocalCommerceStatus.PersistenceFailure,ex.Phase);}
        catch(LocalSkillRuleException ex){return Failure(LocalCommerceStatus.Rejected,ex.Message,
            commerce is LocalCashBuyCommand?(ushort)20:ex.Code);}
        catch(InvalidDataException ex)
        {
            if(ex.Data[nameof(LocalNpcPurchaseStage)] is LocalNpcPurchaseStage rejectedStage)npcStage=rejectedStage;
            if(commerce is LocalCashPackageOpenCommand or LocalAvatarBoxCommand)
                return Failure(LocalCommerceStatus.Rejected,ex.Message,0,LocalGiftBoxRules.FailureOf(ex));
            bool capacity=ex.Message.Contains("full",StringComparison.OrdinalIgnoreCase) || ex.Data.Contains(nameof(LocalAssetLimitKind));
            ushort error=ex.Data["CashError"] is ushort cashError?cashError:(ushort)(commerce switch {LocalEquipmentRepairCommand=>0,LocalDisassembleCommand when !capacity=>0,LocalCashBuyCommand when capacity=>4,LocalCashBuyCommand=>20,_=>4});
            if(commerce is LocalMailClaimCommand && ex.Data[nameof(LocalAssetLimitKind)] is LocalAssetLimitKind.Gold or LocalAssetLimitKind.Weight)
                error=10;
            else if(commerce is LocalMailChangeCommand)
                error=ex.Message.Contains("Saved mailbox is full",StringComparison.OrdinalIgnoreCase)?(ushort)105:(ushort)22;
            if(commerce is LocalAccountCargoGoldCommand)
                error=ex.Message switch {"Account cargo gold limit exceeded"=>95,"Carried gold would exceed the prepared level limit"=>94,_=>10};
            return Failure(LocalCommerceStatus.Rejected,ex.Message,error,npcBagFull:commerce is LocalNpcBuyCommand && LocalGiftBoxRules.FailureOf(ex)==LocalGiftFailure.Inventory);
        }
        catch(OverflowException){return Failure(LocalCommerceStatus.Rejected,"Commerce quantity or wallet overflow",commerce is LocalCashBuyCommand?(ushort)20:(ushort)4);}
    }
    private static ImmutableArray<LocalFateExchangeCount> SeriaCounts(LocalAssetsSnapshot assets,DateTimeOffset now)
        =>[new(LocalSeriaExchangeRules.Product,(int)Math.Min(1u,LocalSeriaExchangeRules.Purchased(assets,now)))];
    private static ImmutableArray<LocalAssetDebit> PurchaseMaterials(LocalAssetsSnapshot assets,LocalNpcOffer offer,uint count,long now,bool allowAccountCargo=false)
    {
        if(offer.Materials.IsDefault || offer.Materials.Length>2 || offer.Materials.Any(m=>m.TemplateId==0 || m.Count==0)
            || offer.Materials.Select(m=>m.TemplateId).Distinct().Count()!=offer.Materials.Length)
            throw new InvalidDataException("NPC material purchase cost is invalid");
        var debits=ImmutableArray.CreateBuilder<LocalAssetDebit>();
        var all=LocalItemRules.All(assets);
        foreach(var material in offer.Materials)
        {
            ulong left=checked((ulong)material.Count*count);
            DebitFrom(0);
            if(left!=0&&allowAccountCargo)DebitFrom(12);
            if(left!=0)throw new InvalidDataException("Insufficient NPC purchase materials");

            void DebitFrom(byte location)
            {
                foreach(var row in all.Where(r=>r.Location==location && r.Template.Kind==LocalItemKind.Stackable
                    && r.Template.TemplateId==material.TemplateId && !r.Attributes.Locked
                    && !LocalFixedExpirationPolicy.IsExpired(r,now)).OrderBy(r=>r.Slot))
                {
                    uint take=(uint)Math.Min(left,row.Count);if(take>0)debits.Add(new(row.InstanceId,take,row));left-=take;if(left==0)break;
                }
            }
        }
        return debits.ToImmutable();
    }
    internal static bool AccountCargoChanged(LocalAssetsSnapshot before,LocalAssetsSnapshot after)
    {
        if(before.AccountCargoCapacity!=after.AccountCargoCapacity||before.AccountCargoGold!=after.AccountCargoGold)
            return true;
        var beforeRows=LocalItemRules.All(before).Where(r=>r.Location==12).OrderBy(r=>r.Slot).ToArray();
        var afterRows=LocalItemRules.All(after).Where(r=>r.Location==12).OrderBy(r=>r.Slot).ToArray();
        if(beforeRows.Length!=afterRows.Length)return true;
        for(int i=0;i<beforeRows.Length;i++)
            if(!LocalItemRules.Same(beforeRows[i],afterRows[i]))return true;
        return false;
    }
    private sealed class Prepared : IPreparedCommandEffect
    {
        private readonly IPreparedLocalAssetsWrite _write;private readonly CommandEffect _failure;private int _disposed;
        private readonly LocalSeriaExchangeProof? _seria;private readonly Func<DateTimeOffset>? _clock;
        private readonly (long Start,long End)? _cashWindow;
        private readonly long? _repurchaseDeadline;
        public CommandEffect Success {get;}
        public Prepared(IPreparedLocalAssetsWrite write,LocalAccountSnapshot beforeAccount,LocalAssetsSnapshot before,LocalCharacter plannedCharacter,
            LocalAssetsSnapshot planned,LocalCommerceStatus status,ImmutableArray<(long Mail,long Claim)> claims,long mailId,string? request,string scene,bool refreshPets,
            uint openedBoxTemplate,ImmutableDictionary<uint,byte> giftAttachments,ImmutableArray<LocalGiftBoxReward> giftRewards,ImmutableArray<LocalAssetDebit> giftDebits,LocalSeriaExchangeProof? seria,Func<DateTimeOffset>? clock,ILocalCommerceCatalog catalog,uint consumedTicketId=0,ushort chargedFatigue=0,
            (long Start,long End)? cashWindow=null,Client110RepurchaseLedger? repurchase=null,Client110RepurchaseEntry? returnedItem=null)
        {
            _seria=seria;_clock=clock;_cashWindow=cashWindow;
            _repurchaseDeadline=returnedItem is null?null:LocalFixedExpirationPolicy.EffectiveDeadline(returnedItem.Sold);
            _write=write;var account=write.ProposedAccount;var assets=write.ProposedAssets;
            planned=LocalBattlePassGameplayProgress.Normalize(write,beforeAccount,before,plannedCharacter,planned);
            ValidatePrepared(beforeAccount,before,plannedCharacter,planned,account,assets);
            var prior=LocalItemRules.All(before).ToDictionary(r=>r.InstanceId,r=>r.Count);
            foreach(var debit in giftDebits)prior[debit.InstanceId]=checked(prior[debit.InstanceId]-debit.Count);
            // 开盒发放和回报必须使用同一目标栏位，否则共用材料已入账却不会触发 N13/list45。
            var grants=LocalItemRules.All(assets).Where(r=>r.Location==(openedBoxTemplate!=0
                    ?LocalItemRules.GrantLocation(r.Template):LocalItemRules.BagLocation(r.Template))
                &&r.Count>prior.GetValueOrDefault(r.InstanceId))
                .Select(r=>new LocalAssetGrantResult(r.InstanceId,r.Template.TemplateId,r.Location,r.Slot,r.Count-prior.GetValueOrDefault(r.InstanceId))).OrderBy(r=>r.Slot).ToImmutableArray();
            if(status==LocalCommerceStatus.Disassembled)LocalEpicBookRules.RequireDisassemblyRewardCapacity(grants.Length,assets.EpicPieces.Count(x=>x.Value>before.EpicPieces.GetValueOrDefault(x.Key)));
            if(returnedItem is not null)Client110RepurchaseLedger.ValidateReturn(before,assets,grants,returnedItem);
            var result=new LocalCommerceOutcome(status,account,assets,grants,claims,mailId,true)
                {Repurchase=repurchase,MailClaimBeforeAssets=status==LocalCommerceStatus.MailClaimed?before:null,
                    EpicPieceGrants=status==LocalCommerceStatus.Disassembled?assets.EpicPieces.Where(x=>x.Value>before.EpicPieces.GetValueOrDefault(x.Key))
                        .ToImmutableDictionary(x=>x.Key,x=>checked(x.Value-before.EpicPieces.GetValueOrDefault(x.Key))):ImmutableDictionary<uint,int>.Empty,
                    RefreshSkillStyles=beforeAccount.Selected!.Gameplay.SkillStyles is null&&account.Selected!.Gameplay.SkillStyles is not null,
                    RefreshCharacterSlots=before.Premium.CharacterSlotExpansion!=assets.Premium.CharacterSlotExpansion,
                    ExchangeCounts=seria is null?[]:LocalNpcPurchaseExecutor.Counts(catalog,seria.TownScene?.TownCharacter(account)??account.Selected!,assets,2,seria.PurchasedAt),
                    RefreshPets=refreshPets,RefreshPersonalCargo=assets.PersonalCargoCapacity!=before.PersonalCargoCapacity,
                    RefreshExtendedPersonalCargo=assets.ExtendedPersonalCargoCapacity!=before.ExtendedPersonalCargoCapacity,
                    RefreshAccountCargo=AccountCargoChanged(before,assets),
                    RefreshAvatarCapacity=account.Selected!.Gameplay.SpecialAssets.AvatarExpansion!=beforeAccount.Selected!.Gameplay.SpecialAssets.AvatarExpansion,
                    RefreshNameTag=account.Selected!.Gameplay.NameTag!=beforeAccount.Selected!.Gameplay.NameTag,
                    PremiumChanged=account.Premium!=beforeAccount.Premium,
                    OpenedBoxTemplate=openedBoxTemplate,GiftRewardAttachTypes=giftAttachments,GiftRewards=giftRewards,
                    GiftCoins=openedBoxTemplate!=0?checked((uint)Math.Max(0,assets.Coin-before.Coin)):0,
                    GiftGold=openedBoxTemplate!=0?checked((uint)Math.Max(0,assets.Gold-before.Gold)):0,
                    GiftSpecialGrants=openedBoxTemplate==0?[]:account.Selected!.Gameplay.SpecialAssets.Items
                        .Where(row=>!beforeAccount.Selected!.Gameplay.SpecialAssets.Items.Any(old=>old.InstanceId==row.InstanceId))
                        .OrderBy(row=>row.Location).ThenBy(row=>row.Slot).ToImmutableArray(),
                    ConsumedTicketId=consumedTicketId,
                    ChargedFatigue=chargedFatigue};
            var replay=request is null?null:new LocalCommerceReplay(request,assets.Revision,assets.AccountRevision,result){Scene=scene};
            Success=new("LocalCommerce",result with {Replay=replay});
            _failure=new("LocalCommerce",new LocalCommerceOutcome(LocalCommerceStatus.PersistenceFailure,beforeAccount,before,Reason:"Commit")
                {NpcPurchaseStage=status==LocalCommerceStatus.Bought?LocalNpcPurchaseStage.Commit:null});
        }
        public CommandEffect? Commit()
        {
            if(_repurchaseDeadline is {} deadline&&deadline<=(_clock?.Invoke()??DateTimeOffset.UtcNow).ToUnixTimeSeconds())
            {Dispose();return _failure;}
            if(_cashWindow is {} window)
            {
                long now=(_clock?.Invoke()??DateTimeOffset.UtcNow).ToUnixTimeSeconds();
                if(now<window.Start||now>=window.End){Dispose();return _failure;}
            }
            if(_seria is not null&&LocalCashPurchaseLimits.DayStart(_clock?.Invoke()??DateTimeOffset.UtcNow)!=LocalCashPurchaseLimits.DayStart(_seria.PurchasedAt))
            {Dispose();return _failure;}
            try{_write.Commit();return null;}catch(LocalEntryPersistenceException){Dispose();return _failure;}
        }
        public void Dispose(){if(Interlocked.Exchange(ref _disposed,1)==0)_write.Dispose();}
    }
    public static void ValidatePrepared(LocalAccountSnapshot beforeAccount,LocalAssetsSnapshot before,LocalCharacter plannedCharacter,
        LocalAssetsSnapshot planned,LocalAccountSnapshot actualAccount,LocalAssetsSnapshot actual)
    {
        if(!LocalAssetsRules.MatchesMaterialization(before,planned,actual))
            throw new InvalidDataException("Prepared commerce wallets, capacity, receipts or revision differ from plan");
        var actualRows=LocalItemRules.All(actual);var plannedRows=LocalItemRules.All(planned);var priorIds=LocalItemRules.All(before).Concat(beforeAccount.Selected!.Gameplay.ReservedAssets()).Select(r=>r.InstanceId).ToHashSet();
        if(actualRows.Length!=plannedRows.Length || actualRows.Any(r=>r.InstanceId==Guid.Empty) || actualRows.Select(r=>r.InstanceId).Distinct().Count()!=actualRows.Length)
            throw new InvalidDataException("Prepared commerce identities differ from complete plan");
        var positions=new Dictionary<(byte Location,ushort Slot),LocalItemAsset>(actualRows.Length);
        foreach(var row in actualRows)
            if(!positions.TryAdd((row.Location,row.Slot),row))
                throw new InvalidDataException("Prepared commerce contains a duplicate position");
        foreach(var row in plannedRows)
        {
            if(!positions.TryGetValue((row.Location,row.Slot),out var match)
                || row.InstanceId==Guid.Empty && priorIds.Contains(match.InstanceId) || !LocalItemRules.Same(row with {InstanceId=match.InstanceId},match)
                || row.InstanceId!=Guid.Empty && row.InstanceId!=match.InstanceId)throw new InvalidDataException("Prepared commerce asset core/detail differs from plan");
        }
        var plannedProfile=plannedCharacter.Gameplay;
        var actualProfile=actualAccount.Selected!.Gameplay;
        if(!LocalSpecialAssetsRules.MatchesSpecialMaterialization(plannedProfile,actualProfile))
            throw new InvalidDataException("Prepared commerce special instance, core or detail differs from plan");
        var pendingMailAttachments=plannedProfile.Mailbox.Mails
            .SelectMany(mail=>mail.Attachments.Where(attachment=>attachment.Asset.InstanceId==Guid.Empty)
                .Select(attachment=>(mail.MailId,attachment.ClaimId))).ToHashSet();
        var normalized=ReferenceEquals(actualProfile.SpecialAssets,plannedProfile.SpecialAssets)
            ?actualProfile:actualProfile with {SpecialAssets=plannedProfile.SpecialAssets};
        if(pendingMailAttachments.Count!=0)
        {
            normalized=normalized with {Mailbox=actualProfile.Mailbox with {Mails=actualProfile.Mailbox.Mails.Select(mail=>mail with
            {
                Attachments=mail.Attachments.Select(attachment=>pendingMailAttachments.Contains((mail.MailId,attachment.ClaimId))
                    ?attachment with {Asset=attachment.Asset with {InstanceId=Guid.Empty}}
                    :attachment).ToImmutableArray()
            }).ToImmutableArray()}};
        }
        if(!LocalItemRules.SameProfile(normalized,plannedProfile))throw new InvalidDataException("Prepared commerce profile differs from plan");
        var reserved=actualProfile.ReservedAssets();
        if(reserved.Any(r=>r.InstanceId==Guid.Empty) || reserved.Select(r=>r.InstanceId).Concat(actualRows.Select(r=>r.InstanceId)).Distinct().Count()!=reserved.Length+actualRows.Length)
            throw new InvalidDataException("Prepared mailbox attachment identity is empty or has another owner");
        foreach(var (mailId,claimId) in pendingMailAttachments)
        {
            var committed=actualProfile.Mailbox.Mails.Single(mail=>mail.MailId==mailId).Attachments.Single(a=>a.ClaimId==claimId).Asset;
            if(committed.InstanceId==Guid.Empty || priorIds.Contains(committed.InstanceId))throw new InvalidDataException("New mail attachment reused an existing asset identity");
        }
        var expected=LocalAssetsRules.ProposedGameplayAccount(beforeAccount,before,plannedCharacter,actual);
        var normalizedActual=actualAccount with {Selected=actualAccount.Selected with {Gameplay=plannedCharacter.Gameplay},Characters=actualAccount.Characters.Select(c=>c.Id==plannedCharacter.Id?c with {Gameplay=plannedCharacter.Gameplay}:c).ToImmutableArray()};
        if(!LocalAssetsRules.SameAccountFacts(expected,normalizedActual))throw new InvalidDataException("Prepared commerce changed unrelated account or character facts");
        LocalAssetsRules.Validate(actual,actualAccount);LocalMailboxRules.Validate(actualAccount.Selected.Gameplay.Mailbox);
    }

}
