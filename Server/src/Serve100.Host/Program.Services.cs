using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Immutable;
using System.Security.Cryptography;
using Serve100.Game;
using Serve100.Infrastructure.Diagnostics;
using Serve100.Infrastructure.Resources;
using Serve100.Infrastructure.Storage;
using Serve100.Protocol;

namespace Serve100.Host;

public static partial class Program
{
    private static void RegisterServices(HostApplicationBuilder builder,ServerOptions options,LocalEntryOptions gameplay,
        TestModuleOptions testModules,EffectiveConfiguration effective,string root,string pvf,string probe,string? pvfSha256,
        string diagnostics,string stop,MySqlRuntimeConfiguration database,MySqlWriteLease databaseLease,
        MySqlWriteLease? testDatabaseLease,
#if !CLIENT110_ONLY
        CloudDirectAdmission? cloudDirectAdmission,
#endif
        CloudTunnelAdmission? cloudAdmission,
        RuntimeLogging runtimeLog,byte[]? client110DirectKey=null)
    {
        bool bridge110=options.Client110BridgeEnabled;
        builder.Services.AddSingleton(options);
        if(client110DirectKey is not null)
        {
            builder.Services.AddSingleton(sp=>
            {
                var catalog=sp.GetService<LocalChannelCatalog>();
                return new Client110DirectAdmission(client110DirectKey,
                    id=>catalog?.Entries.FirstOrDefault(row=>row.Id==id)?.Name)
                {
                    Salvage = bridge110 && gameplay.LocalAccountEnabled
                        ? new(id=>sp.GetRequiredService<LocalCommerceCatalog>().InspectSalvage(id),
                            id=>sp.GetRequiredService<LocalCommerceCatalog>().SalvageMaterialName(id),
                            ()=>sp.GetRequiredService<LocalCommerceCatalog>().BattlePass,
                            id=>
                            {
                                var expert=sp.GetRequiredService<LocalExpertJobCatalog>();
                                expert.PrepareDisassembly([id]);
                                return LocalSalvageSelection.SupportsUnidentified(expert,id)
                                    && sp.GetRequiredService<LocalCommerceCatalog>().SalePrice(id)>0;
                            }) : null
                };
            });
        }
        bool degrade110Legacy=effective.ResourceBudget.IsClient110&&bridge110;
        builder.Services.AddSingleton(new MySqlStateStore(databaseLease, fastRuntimePath: bridge110,
            client110ExtendedCargo: bridge110));
        builder.Services.AddSingleton<IStateStore>(sp=>sp.GetRequiredService<MySqlStateStore>());
        if(gameplay.LocalAccountEnabled)
        {
            builder.Services.AddSingleton(sp=>new LocalWeaponRentalCatalog(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton(new LocalGmPolicy(gameplay.GmAccounts, gameplay.OperatorGmEnabled));
            builder.Services.AddSingleton(sp=>new LocalGmWeiyangMailRules(sp.GetRequiredService<ILocalWeiyangOddCatalog>(),
                sp.GetRequiredService<ILocalWeiyangAssetCatalog>()));
            builder.Services.AddSingleton(sp=>
            {
                var weiyangMail=sp.GetRequiredService<LocalGmWeiyangMailRules>();
                sp.GetRequiredService<MySqlStateStore>().BindGmWeiyangMailRules(weiyangMail);
                return new LocalGmOperatorService(root,sp.GetRequiredService<LocalGmPolicy>(),
                    sp.GetRequiredService<ILogger<LocalGmOperatorService>>(),sp.GetRequiredService<LocalPvfItemTemplates>(),database.DatabaseId,
                    sp.GetRequiredService<ILocalGmOfflineGrantStore>(),weiyangMail,
                    sp.GetRequiredService<LocalCommerceCatalog>(),
                    id=>sp.GetRequiredService<TcpServer>().FindOnlineGameContext(id),
                    sp.GetService<ILocalQuestCatalog>(),
                    unlockSpecialChannelQuests:!options.Client110StrictEndgameGates,
                    connections:sp.GetService<LocalPlayerConnections>(),
                    growth110:sp.GetService<ILocalClient110GrowthCatalog>(),
                    skills:sp.GetService<ILocalSkillCatalog>(),
                    fameCatalog:sp.GetService<Client110FameCatalog>(),
                    collectBoxes:sp.GetService<ILocalCollectBoxes>());
            });
            // Every durable local contract is served by the same MySqlStateStore owner.
            foreach(var storeContract in new[]{
                typeof(ILocalEntryStore),
                typeof(ILocalAssetsStore),
                typeof(ILocalGmOfflineGrantStore),
                typeof(ILocalPartyDungeonStore),
                typeof(ILocalEvildomWarStore),
                typeof(ILocalEvildomChallengeStore),
                typeof(ILocalExileStore),
                typeof(ILocalBlackPurgatoryStore),
                typeof(ILocalPlayerMailStore),
                typeof(ILocalSocialTransferStore),
                typeof(ILocalClient110FriendDirectory),
                typeof(ILocalAuctionStore),
                typeof(ILocalGuildStore),
                typeof(ILocalGuildPanelStore),
                typeof(ILocalGuildFoundingStore),
                typeof(ILocalGuildLifecycleStore),
                typeof(ILocalGuildCargoStore),
                typeof(ILocalGuildServicesStore),
                typeof(ILocalGuildGrowthStore),
                typeof(ILocalGuildDungeonStore),
                typeof(ILocalGuildPartyDungeonStore),
                typeof(IClient110WeeklyReceiptStore),
            })
                builder.Services.AddSingleton(storeContract,sp=>sp.GetRequiredService<MySqlStateStore>());
        }
        if(testDatabaseLease!=null)
        {
            var testStore=new MySqlStateStore(testDatabaseLease);builder.Services.AddSingleton<ICounterStore>(testStore);
            if(testModules.SharedBoundaryEnabled)builder.Services.AddSingleton<IAdjustmentStore>(testStore);
        }
        (long Bytes,long LastWriteUtcTicks)? verifiedPvfMetadata=null;
        if(!string.IsNullOrWhiteSpace(pvfSha256)&&File.Exists(pvf))
        {
            var pvfInfo=new FileInfo(pvf);
            verifiedPvfMetadata=(pvfInfo.Length,pvfInfo.LastWriteTimeUtc.Ticks);
        }
        builder.Services.AddSingleton(_=>new PvfResourceProvider(pvf,effective.ClientProfilePath,
            Path.Combine(root,"runtime","cache"),pvfSha256,stableSource:true,budgetPolicy:effective.ResourceBudget,
            verifiedSourceMetadata:verifiedPvfMetadata));
        string? dualStageMode=Environment.GetEnvironmentVariable(Client110SummerStageRelease.EnableVariable);
        if(dualStageMode is not (null or "" or "0" or "1"))
            throw new InvalidDataException("Invalid dual festival deployment switch");
        if(dualStageMode=="1")
        {
            string? expectedPvf=Environment.GetEnvironmentVariable("DNF110_STAGE_EXPECTED_PVF_SHA256");
            string? expectedSummer=Environment.GetEnvironmentVariable("DNF110_STAGE_EXPECTED_RESOURCE_SHA256");
            if(!bridge110||!gameplay.LocalAccountEnabled
                ||(cloudAdmission is null&&client110DirectKey is null)
                ||expectedPvf is not {Length:64}||!expectedPvf.All(Uri.IsHexDigit)
                ||expectedSummer is not {Length:64}||!expectedSummer.All(Uri.IsHexDigit)
                ||!string.Equals(pvfSha256,expectedPvf,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Dual festival requires authenticated 110CN admission and matching reviewed resources");
            builder.Services.AddSingleton(sp=>
            {
                var pair=LocalMidsummer2021Catalog.PrepareCoexistingPair(sp.GetRequiredService<PvfResourceProvider>(),
                    expectedPvf,expectedSummer,sp.GetRequiredService<LocalPvfItemTemplates>());
                return new Client110SummerStageRelease(pair.Summer);
            });
        }

        builder.Services.AddSingleton(_=>Client110SupplementalCatalog.LoadFromDirectory(
            Path.Combine(AppContext.BaseDirectory,"Data","110CN")));
        builder.Services.AddSingleton(sp=>new Client110GrowthCatalog(sp.GetService<PvfResourceProvider>(),sp.GetService<LocalPvfItemTemplates>()));
        builder.Services.AddSingleton<ILocalClient110GrowthCatalog>(sp=>sp.GetRequiredService<Client110GrowthCatalog>());
        builder.Services.AddSingleton(sp=>Client110AccountFlagResources.Read(sp.GetService<PvfResourceProvider>()));
        if (bridge110 && gameplay.LocalAccountEnabled)
        {
            builder.Services.AddSingleton(_ => Client110FestivalCatalog.LoadFromDirectory(
                Path.Combine(AppContext.BaseDirectory, "Data", "110CN")));
            builder.Services.AddSingleton<IClient110DumplingHouseStore>(sp=>sp.GetRequiredService<MySqlStateStore>());
            builder.Services.AddSingleton<IClient110DumplingMissionStore>(sp=>sp.GetRequiredService<MySqlStateStore>());
            builder.Services.AddSingleton(sp=>Client110DumplingMissionSupport.Load(sp.GetRequiredService<PvfResourceProvider>(),
                sp.GetRequiredService<LocalPvfItemTemplates>(),sp.GetRequiredService<Client110FestivalCatalog>()));
            builder.Services.AddSingleton<IClient110AchievementStore>(sp => sp.GetRequiredService<MySqlStateStore>());
            builder.Services.AddSingleton(sp => Client110AchievementSupport.Load(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton<IClient110AdventureCollectionStore>(sp => sp.GetRequiredService<MySqlStateStore>());
            builder.Services.AddSingleton(sp => Client110AdventureCollectionSupport.Load(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton<IClient110MonsterCollectionStore>(sp => sp.GetRequiredService<MySqlStateStore>());
            builder.Services.AddSingleton(sp => Client110MonsterCollectionSupport.Load(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton<IClient110ItemDictionaryBookmarkStore>(sp => sp.GetRequiredService<MySqlStateStore>());
            builder.Services.AddSingleton<IClient110SkinStorageStore>(sp => sp.GetRequiredService<MySqlStateStore>());
            builder.Services.AddSingleton(sp => new Client110SkinStorageCatalog(sp.GetRequiredService<PvfResourceProvider>(), sp.GetRequiredService<LocalPvfItemTemplates>()));
            builder.Services.AddSingleton<IClient110SkinStorageCatalog>(sp => sp.GetRequiredService<Client110SkinStorageCatalog>());
            builder.Services.AddSingleton<ILocalAradGabrielStore>(sp => sp.GetRequiredService<MySqlStateStore>());
            builder.Services.AddSingleton(sp => LocalAradGabrielSupport.Load(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton(sp => Client110ReturnSupport.Load(
                sp.GetRequiredService<PvfResourceProvider>(), sp.GetRequiredService<LocalPvfItemTemplates>(),
                sp.GetRequiredService<Client110FameCatalog>(), sp.GetService<ILocalCollectBoxes>()));
            builder.Services.AddSingleton<IClient110CardLotteryStore>(sp => sp.GetRequiredService<MySqlStateStore>());
            builder.Services.AddSingleton<IClient110AttendanceEventsStore>(sp => sp.GetRequiredService<MySqlStateStore>());
            builder.Services.AddSingleton<IClient110GrowthSupportStore>(sp => sp.GetRequiredService<MySqlStateStore>());
            builder.Services.AddSingleton<IClient110NightmareCloisterStore>(sp => sp.GetRequiredService<MySqlStateStore>());
            builder.Services.AddSingleton<Client110NightmareCloisterRunRegistry>();
            builder.Services.AddSingleton<IClient110ChnWeeklyMissionStore>(sp => sp.GetRequiredService<MySqlStateStore>());
            builder.Services.AddSingleton<IClient110DungeonAndLifeStore>(sp => sp.GetRequiredService<MySqlStateStore>());
            builder.Services.AddSingleton<IClient110AdvancedDungeonStore>(sp => sp.GetRequiredService<MySqlStateStore>());
            builder.Services.AddSingleton<IClient110AccountFriendStore>(sp => sp.GetRequiredService<MySqlStateStore>());
            builder.Services.AddSingleton(sp => Client110CardLotterySupport.Load(
                sp.GetRequiredService<PvfResourceProvider>(), sp.GetRequiredService<LocalPvfItemTemplates>()));
            builder.Services.AddSingleton(sp => Client110AttendanceEventsSupport.Load(
                sp.GetRequiredService<PvfResourceProvider>(), sp.GetRequiredService<LocalPvfItemTemplates>()));
            builder.Services.AddSingleton(sp => Client110GrowthSupportSupport.Load(
                sp.GetRequiredService<PvfResourceProvider>(), sp.GetRequiredService<LocalPvfItemTemplates>()));
            builder.Services.AddSingleton(sp => Client110NightmareCloisterSupport.Load(
                sp.GetRequiredService<PvfResourceProvider>(), sp.GetRequiredService<LocalPvfItemTemplates>()));
            builder.Services.AddSingleton(sp =>
            {
                var support = Client110ChnWeeklyMissionSupport.Load(
                    sp.GetRequiredService<PvfResourceProvider>(), sp.GetRequiredService<LocalPvfItemTemplates>(),
                    gameplay.RaidLobbiesEnabled && gameplay.ClientDelegatedCombatEnabled && CanCompleteHardSiroco(sp));
                sp.GetRequiredService<MySqlStateStore>().BindClient110WeeklyMissions(support.Catalog);
                return support;
            });
            builder.Services.AddSingleton(sp => Client110ExchangePaymentItemSupport.Load(
                sp.GetRequiredService<PvfResourceProvider>(), sp.GetRequiredService<LocalPvfItemTemplates>()));
        }
        if (bridge110 && gameplay.LocalAccountEnabled)
            builder.Services.AddSingleton(sp => Client110MainMissionSupport.Load(
                sp.GetRequiredService<PvfResourceProvider>(), sp.GetRequiredService<LocalPvfItemTemplates>(),
                sp.GetRequiredService<Client110FameCatalog>(), sp.GetService<ILocalCollectBoxes>()));
        builder.Services.AddSingleton(sp=>new Client110FameCatalog(sp.GetService<PvfResourceProvider>(),sp.GetService<ILocalClient110GrowthCatalog>(),sp.GetService<Client110AccountFlagCatalog>(),sp.GetService<ILocalWeiyangOddCatalog>()));
        builder.Services.AddSingleton(sp=>Client110LegionBakalCatalog.Load(sp.GetService<IResourceProvider>()));
        builder.Services.AddSingleton(sp=>
        {
            var legionBakal=sp.GetRequiredService<Client110LegionBakalCatalog>();
            var bakal=legionBakal.BakalRaid;
            var pvf=sp.GetService<LocalPvfItemTemplates>();
            var nativeResources = bridge110 && sp.GetService<PvfResourceProvider>() is { BudgetPolicy.IsClient110: true } resources
                ? resources : null;
            return new Client110BakalRaidOptions(
                StrictGates:options.Client110StrictEndgameGates,
                EnforceWeeklyQuotas:options.Client110StrictEndgameGates||options.Client110EnforceEndgameQuotas,
                WeeklyStore:sp.GetService<IClient110AdvancedDungeonStore>(),
                CustomRewardPool:bakal.BasicFlipRewardPool.Concat(bakal.SpecialFlipRewardPool).Append(bakal.HardModeBonusRewardItemId).ToArray(),
                ItemTemplates:sp.GetService<ILocalItemTemplates>(),
                PrepareItems:pvf is null ? null : ids => _ = pvf.Prepare(ids),
                EquipmentRewards:legionBakal.EquipmentRewards,
                StartCountdownSeconds:3,
                EntryTicketItemId:bakal.EntryTicketItemId,
                EnforceEntryTicket:true,
                MaxPotionCount:bakal.MaxPotionCount,
                GuaranteePartyPotionCount:bakal.GuaranteePartyPotionCount,
                LimitedPotionItemIds:bakal.LimitedPotionItemIds,
                GuaranteePartyCoinCount:bakal.GuaranteePartyCoinCount,
                EndRaidOnPalaceClear:false,
                EventDrivenEndingEnabled:options.UseClient110BakalEventDrivenEnding(),
                EndingMovieSeconds:options.Client110BakalEndingMovieSeconds,
                EndingCardsSeconds:options.Client110BakalEndingCardsSeconds,
                AuctionBreakSeconds:1,
                FlipCatalog:nativeResources is not null && pvf is not null ? Client110BakalFlipCatalog.Load(nativeResources, pvf) : null,
                AuctionCatalog:nativeResources is not null && pvf is not null ? Client110BakalAuctionCatalog.Load(nativeResources, pvf) : null,
                MonsterBuffCatalog:nativeResources is not null ? Client110BakalMonsterBuffCatalog.Load(nativeResources) : null);
        });
        builder.Services.AddSingleton(sp=>new Client110BakalRaidModule.Client110BakalRaidCoordinator(
            sp.GetRequiredService<Client110BakalRaidOptions>(),
            parties:sp.GetService<LocalPartyWorld>()));
        if (bridge110 && gameplay.LocalAccountEnabled)
            builder.Services.AddSingleton<IClient110GuildPersistence>(sp => sp.GetRequiredService<MySqlStateStore>());
        builder.Services.AddSingleton(sp => new Client110GuildStateStore(
            Path.Combine(root, "runtime", "guild110-state.json"), sp.GetService<IClient110GuildPersistence>()));
        builder.Services.AddSingleton<LocalAvatarCompoundCatalog>();
        builder.Services.AddSingleton<LocalAbsoluteAvatarCatalog>();
        builder.Services.AddSingleton<LocalUniqueAvatarCatalog>();
        builder.Services.AddSingleton<LocalAvatarDrillCatalog>();
        builder.Services.AddSingleton<LocalEmblemSocketCatalog>();
        builder.Services.AddSingleton<LocalEmblemUpgradeCatalog>();
        builder.Services.AddSingleton<LocalCardUpgradeCatalog>();
        builder.Services.AddSingleton<LocalAvatarConversionCatalog>();
        builder.Services.AddSingleton<LocalPetEvolutionCatalog>();
        builder.Services.AddSingleton<LocalAvatarDisassemblyCatalog>();
        builder.Services.AddSingleton<LocalEmblemCompoundCatalog>();
        builder.Services.AddSingleton<LocalAuraSkinCatalog>();
        builder.Services.AddSingleton<LocalPetNameCatalog>();
        builder.Services.AddSingleton<IResourceProvider>(sp=>sp.GetRequiredService<PvfResourceProvider>());
        builder.Services.AddSingleton(sp=>new LocalGmApcCatalog(sp.GetRequiredService<PvfResourceProvider>()));
        if(gameplay.LocalAccountEnabled)
        {
            builder.Services.AddSingleton(sp=>new LocalCharacterTemplates(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton(sp=>LoadLegacyService(sp,degrade110Legacy,"AradConquest",
                ()=>LocalAradConquestResources.Load(sp.GetRequiredService<PvfResourceProvider>()),EmptyAradConquestCatalog));
            builder.Services.AddSingleton(sp=>
            {
                var catalog=sp.GetRequiredService<LocalAradConquestCatalog>();
                var templates=sp.GetRequiredService<LocalPvfItemTemplates>();
                if(!degrade110Legacy||catalog.Zones.Count>0)
                    PrepareLegacyService(sp,degrade110Legacy,"AradConquestRewards",
                        ()=>LocalAradConquestResources.PrepareRewards(sp.GetRequiredService<PvfResourceProvider>(),templates,catalog));
                return new LocalAradConquestService(catalog,templates,sp.GetRequiredService<ILocalAradRosterProvider>(),
                    sp.GetRequiredService<ILocalAssetsStore>(),(ILocalAradStore)sp.GetRequiredService<ILocalAssetsStore>());
            });
            builder.Services.AddSingleton(sp=>new LocalPvfCharacterRenameCatalog(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton(sp=>new LocalSkillCatalog(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton<ILocalSkillCatalog>(sp=>sp.GetRequiredService<LocalSkillCatalog>());
            builder.Services.AddSingleton(sp=>new LocalProgressionCatalog(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton<ILocalProgressionCatalog>(sp=>sp.GetRequiredService<LocalProgressionCatalog>());
            builder.Services.AddSingleton(sp=>new LocalExpertJobCatalog(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton<ILocalExpertJobCatalog>(sp=>sp.GetRequiredService<LocalExpertJobCatalog>());
            builder.Services.AddSingleton(sp=>new LocalQuestCatalog(sp.GetRequiredService<PvfResourceProvider>(),
                gameplay.ExperienceMultiplier,sp.GetRequiredService<ILocalExpertJobCatalog>())
                {
                    GuideFameCatalog=bridge110?sp.GetRequiredService<Client110FameCatalog>():null,
                    Client110Fate=bridge110?sp.GetRequiredService<ILocalFateCatalog>():null,
                    GuideGrowthCatalog=bridge110?sp.GetRequiredService<ILocalClient110GrowthCatalog>():null
                });
            builder.Services.AddSingleton<ILocalQuestCatalog>(sp=>sp.GetRequiredService<LocalQuestCatalog>());
            builder.Services.AddSingleton(sp=>new LocalArcadeCatalog(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton<ILocalArcadeCatalog>(sp=>sp.GetRequiredService<LocalArcadeCatalog>());
            builder.Services.AddSingleton(sp=>new LocalCommerceCatalog(sp.GetRequiredService<PvfResourceProvider>())
            {
                BattlePassSchedule = gameplay.BattlePassSchedule(),
                SeriaProducts = bridge110 ? sp.GetRequiredService<Client110FestivalCatalog>().SeriaProducts : [],
                DaphneEnabled = bridge110 && sp.GetRequiredService<Client110FestivalCatalog>().DaphneEnabled
            });
            builder.Services.AddSingleton(sp=>new LocalRuneReconfigurationCatalog(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton(sp=>new LocalRuneSynthesisCatalog(sp.GetRequiredService<PvfResourceProvider>(),sp.GetRequiredService<LocalCommerceCatalog>()));
            builder.Services.AddSingleton(sp=>new LocalDisguiseCatalog(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton(sp=>new LocalUniqueAvatarActionCatalog(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton(sp=>new LocalAvatarCloneCatalog(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton<ILocalCommerceCatalog>(sp=>sp.GetRequiredService<LocalCommerceCatalog>());
            builder.Services.AddSingleton<ILocalEpicPieceCatalog>(sp=>new LocalEpicPieceCatalog(sp.GetRequiredService<PvfResourceProvider>(),sp.GetRequiredService<LocalPvfItemTemplates>()));
            builder.Services.AddSingleton(sp=>new LocalPvfContainerCouponCatalog(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton(sp=>new LocalPvfCargoStageGiftCatalog(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton(sp=>new LocalEquipmentCraftCatalog(sp.GetRequiredService<PvfResourceProvider>(),sp.GetRequiredService<LocalCommerceCatalog>())
                {InheritanceEmblems=sp.GetRequiredService<LocalEmblemSocketCatalog>()});
            builder.Services.AddSingleton<ILocalEquipmentCraftCatalog>(sp=>sp.GetRequiredService<LocalEquipmentCraftCatalog>());
            builder.Services.AddSingleton(sp=>new LocalPvfAncientHeroLuckyBoxCatalog(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton(sp=>new LocalPvfRandomBoxCatalog(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton(sp=>new Client110SewingMachineCatalog(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton<ILocalSewingMachineCatalog>(sp=>sp.GetRequiredService<Client110SewingMachineCatalog>());
            builder.Services.AddSingleton(sp=>new LocalCashAvatarCatalog(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton<ILocalCashAvatarCatalog>(sp=>sp.GetRequiredService<LocalCashAvatarCatalog>());
            builder.Services.AddSingleton(sp=>new LocalPvfItemTemplates(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton<ILocalItemTemplates>(sp=>sp.GetRequiredService<LocalPvfItemTemplates>());
            builder.Services.AddSingleton<LocalClient110WorkshopCatalog>();
            builder.Services.AddSingleton(sp=>new LocalCargoTransportCatalog(sp.GetRequiredService<PvfResourceProvider>(),sp.GetRequiredService<ILocalItemTemplates>(),sp.GetRequiredService<LocalCommerceCatalog>()));
            builder.Services.AddSingleton<ILocalCargoTransportCatalog>(sp=>sp.GetRequiredService<LocalCargoTransportCatalog>());
            builder.Services.AddSingleton(sp=>new LocalMileageResources(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton(sp=>new LocalMidsummer2021Catalog(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton(sp=>{var catalog=new LocalDamageFontCatalog(sp.GetRequiredService<PvfResourceProvider>(),sp.GetRequiredService<LocalPvfItemTemplates>());PrepareLegacyService(sp,degrade110Legacy,"DamageFontCatalog",()=>_=catalog.Prepare());return catalog;});
            builder.Services.AddSingleton(sp=>{var catalog=new LocalAuraEmblemMoveCatalog(sp.GetRequiredService<PvfResourceProvider>());PrepareLegacyService(sp,degrade110Legacy,"AuraEmblemMoveCatalog",catalog.PrepareSource);return catalog;});
            builder.Services.AddSingleton(sp=>{var catalog=new LocalEpicDesignCatalog(sp.GetRequiredService<PvfResourceProvider>());PrepareLegacyService(sp,degrade110Legacy,"EpicDesignCatalog",()=>_=catalog.PrepareAll(490708785));return catalog;});
            builder.Services.AddSingleton(sp=>new LocalBackgroundResources(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton<LocalWeiyangOddCatalog>();
            builder.Services.AddSingleton<ILocalWeiyangOddCatalog>(sp=>sp.GetRequiredService<LocalWeiyangOddCatalog>());
            builder.Services.AddSingleton<LocalWeiyangDungeonCatalog>();
            builder.Services.AddSingleton<ILocalWeiyangDungeonCatalog>(sp=>sp.GetRequiredService<LocalWeiyangDungeonCatalog>());
            builder.Services.AddSingleton<LocalWeiyangAssetCatalog>();
            builder.Services.AddSingleton<ILocalWeiyangAssetCatalog>(sp=>sp.GetRequiredService<LocalWeiyangAssetCatalog>());
            builder.Services.AddSingleton<LocalWeiyangRuntimeCatalog>();
            builder.Services.AddSingleton<ILocalWeiyangRuntimeCatalog>(sp=>sp.GetRequiredService<LocalWeiyangRuntimeCatalog>());
            builder.Services.AddSingleton<LocalWeiyangOddPlanner>();
            builder.Services.AddSingleton(sp=>
            {
                sp.GetRequiredService<LocalWeiyangAssetCatalog>().Prepare();
#if !CLIENT110_ONLY
                if(!bridge110)
                    sp.GetRequiredService<LocalWeiyangRuntimeCatalog>().Prepare();
#endif
                return new LocalWeiyangGroundRules(sp.GetRequiredService<ILocalWeiyangDungeonCatalog>(),
                    sp.GetRequiredService<ILocalWeiyangRuntimeCatalog>(),sp.GetRequiredService<ILocalWeiyangOddCatalog>(),sp.GetRequiredService<ILocalWeiyangAssetCatalog>());
            });
            builder.Services.AddSingleton<LocalWeiyangStaticChestCatalog>();
            builder.Services.AddSingleton<LocalWeiyangCompassBoxCatalog>();
            builder.Services.AddSingleton<ILocalWeiyangCompassBoxCatalog>(sp=>sp.GetRequiredService<LocalWeiyangCompassBoxCatalog>());
            builder.Services.AddSingleton<LocalInventorySortCatalog>();
            builder.Services.AddSingleton(sp=>new LocalPlayerMailPolicy(sp.GetRequiredService<PvfResourceProvider>(),sp.GetRequiredService<ILocalItemTemplates>(),sp.GetRequiredService<ILocalWeiyangAssetCatalog>()));
            builder.Services.AddSingleton<ILocalPlayerMailPolicy>(sp=>sp.GetRequiredService<LocalPlayerMailPolicy>());
            builder.Services.AddSingleton<LocalCrossAccountMailModule>();
            builder.Services.AddSingleton<LocalPlayerTradeModule>();
            builder.Services.AddSingleton(sp=>new LocalExpertJobShopModule(sp.GetRequiredService<ILocalSocialTransferStore>(),
                sp.GetRequiredService<ILocalExpertJobCatalog>(),sp.GetRequiredService<ILocalItemTemplates>(),
                sp.GetRequiredService<ILocalEquipmentCraftCatalog>(),sp.GetRequiredService<ILocalCommerceCatalog>())
            {
                Towns=sp.GetRequiredService<ILocalTownRoutes>(),
                Quests=sp.GetRequiredService<ILocalQuestCatalog>(),
                PrepareEquipment=ids=>sp.GetRequiredService<LocalEquipmentCraftCatalog>().Prepare(ids),
                PrepareDisassembly=ids=>
                {
                    var prepared=ids.ToArray();sp.GetRequiredService<LocalExpertJobCatalog>().PrepareDisassembly(prepared);
                    sp.GetRequiredService<LocalCommerceCatalog>().PreheatItems(prepared);
                },
                Growth110=sp.GetRequiredService<ILocalClient110GrowthCatalog>()
            });
            builder.Services.AddSingleton<LocalAuctionCatalog>();
            builder.Services.AddSingleton<ILocalAuctionCatalog>(sp=>sp.GetRequiredService<LocalAuctionCatalog>());
            builder.Services.AddSingleton<LocalAuctionModule>();
            builder.Services.AddSingleton<ILocalGuildCatalog,LocalGuildCatalog>();
            builder.Services.AddSingleton<ILocalGuildGrowthCatalog,LocalGuildGrowthCatalog>();
            builder.Services.AddSingleton<ILocalGuildDungeonCatalog,LocalGuildDungeonCatalog>();
            builder.Services.AddSingleton<ILocalGuildCargoPolicy>(sp=>new LocalGuildCargoCatalog(sp.GetRequiredService<PvfResourceProvider>(),sp.GetRequiredService<ILocalPlayerMailPolicy>()));
            builder.Services.AddSingleton<LocalGuildLifecycleModule>();
            builder.Services.AddSingleton<LocalGuildCreationModule>();
            builder.Services.AddSingleton<LocalTutorialCatalog>();
            builder.Services.AddSingleton<ILocalTutorialCatalog>(sp=>sp.GetRequiredService<LocalTutorialCatalog>());
            builder.Services.AddSingleton<ILocalCharacterTemplates>(sp=>new LocalGameplayCharacterTemplates(sp.GetRequiredService<LocalCharacterTemplates>(),sp.GetRequiredService<ILocalSkillCatalog>(),sp.GetRequiredService<ILocalProgressionCatalog>(),tutorials:sp.GetRequiredService<ILocalTutorialCatalog>()));
            builder.Services.AddSingleton(sp=>new LocalTownRoutes(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton<ILocalTeleportCatalog>(sp=>sp.GetRequiredService<LocalPvfItemTemplates>().Teleports);
            builder.Services.AddSingleton<ILocalCollectBoxes,LocalCollectBoxCatalog>();
            builder.Services.AddSingleton(sp=>new LocalFateCatalog(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton<ILocalFateCatalog>(sp=>sp.GetRequiredService<LocalFateCatalog>());
            builder.Services.AddSingleton(sp=>new LocalFateExchangeCatalog(sp.GetRequiredService<PvfResourceProvider>(),null));
            builder.Services.AddSingleton<ILocalFateExchangeCatalog>(sp=>sp.GetRequiredService<LocalFateExchangeCatalog>());
            builder.Services.AddSingleton(sp=>new LocalFateRewardBoxCatalog(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton<ILocalFateRewardBoxCatalog>(sp=>sp.GetRequiredService<LocalFateRewardBoxCatalog>());
            builder.Services.AddSingleton<ILocalTownRoutes>(sp =>
            {
                ILocalTownRoutes routes = new LocalFateTownRoutes(sp.GetRequiredService<LocalTownRoutes>(), sp.GetRequiredService<ILocalFateCatalog>());
                if (bridge110)
                    routes = new Client110NightmareTownRoutes(routes, enabled: true);
                return routes;
            });
            builder.Services.AddSingleton<ILocalDungeonCatalog>(sp=>new LocalDungeonCatalog(sp.GetRequiredService<PvfResourceProvider>(),sp.GetRequiredService<ILocalQuestCatalog>(),
                gameplay.ClientDelegatedCombatEnabled?sp.GetRequiredService<ILocalWisdomEquipmentCatalog>():null,tutorials:sp.GetRequiredService<ILocalTutorialCatalog>(),
                guildDungeons:sp.GetRequiredService<ILocalGuildDungeonCatalog>(),
                client110StormCastleAdventureFame:options.Client110StormCastleAdventureFame));
            builder.Services.AddSingleton(sp=>new LocalOculusCatalog(sp.GetRequiredService<PvfResourceProvider>(),gameplay.UnlimitedRaidChallenges));
            builder.Services.AddSingleton<ILocalOculusCatalog>(sp=>sp.GetRequiredService<LocalOculusCatalog>());
            builder.Services.AddSingleton(sp=>new LocalEvildomWarCatalog(sp.GetRequiredService<PvfResourceProvider>(),gameplay.UnlimitedRaidChallenges));
            builder.Services.AddSingleton<ILocalEvildomWarCatalog>(sp=>sp.GetRequiredService<LocalEvildomWarCatalog>());
            builder.Services.AddSingleton(sp=>new LocalEvildomWarRewardCatalog(sp.GetRequiredService<ILocalEvildomWarCatalog>(),sp.GetRequiredService<LocalCommerceCatalog>()));
            builder.Services.AddSingleton<ILocalEvildomWarRewardCatalog>(sp=>sp.GetRequiredService<LocalEvildomWarRewardCatalog>());
            builder.Services.AddSingleton(sp=>new LocalEvildomChallengeCatalog(sp.GetRequiredService<PvfResourceProvider>(),sp.GetRequiredService<LocalPvfItemTemplates>()));
            builder.Services.AddSingleton<ILocalEvildomChallengeCatalog>(sp=>sp.GetRequiredService<LocalEvildomChallengeCatalog>());
            if(gameplay.RaidLobbiesEnabled)
            {
            builder.Services.AddSingleton(sp=>new LocalRaidResourceCatalog(sp.GetRequiredService<PvfResourceProvider>()));
            builder.Services.AddSingleton<LocalRaidStageCatalog>(sp=>
            {
                var catalog=new LocalRaidStageCatalog(sp.GetRequiredService<PvfResourceProvider>(),sp.GetRequiredService<LocalRaidResourceCatalog>(),
                    pvfSha256 is {} hash?new(hash,new FileInfo(pvf).Length):null);
                catalog.Prepare();return catalog;
            });
            builder.Services.AddSingleton<ILocalRaidStageCatalog>(sp=>sp.GetRequiredService<LocalRaidStageCatalog>());
            builder.Services.AddSingleton(sp=>
            {
                var catalog=new LocalRaidDungeonCatalog(sp.GetRequiredService<PvfResourceProvider>(),sp.GetRequiredService<LocalRaidResourceCatalog>(),
                    sp.GetRequiredService<ILocalRaidStageCatalog>());catalog.Prepare();return catalog;
            });
            builder.Services.AddSingleton<ILocalRaidDungeonCatalog>(sp=>sp.GetRequiredService<LocalRaidDungeonCatalog>());
            builder.Services.AddSingleton<LocalRaidSharedSourceCatalog>(sp=>
            {
                if(pvfSha256 is not {} hash)throw new InvalidDataException("Shared source preparation requires its verified provider archive");
                return new(sp.GetRequiredService<PvfResourceProvider>(),sp.GetRequiredService<LocalRaidStageCatalog>().AllPrograms,
                    new(hash,new FileInfo(pvf).Length),sp.GetRequiredService<LocalRaidDungeonCatalog>());
            });
            builder.Services.AddSingleton<SirocoBossFormSourceBindings>(sp=>
            {
                if(!sp.GetRequiredService<ILocalRaidStageCatalog>().TryGetOrdinary(6,out var program))
                    throw new InvalidDataException("Raid form preparation requires its verified ordinary Siroco source.");
                return sp.GetRequiredService<LocalRaidSharedSourceCatalog>().Forms(program)
                    ??throw new InvalidDataException("Missing ordinary form binding");
            });
            if(gameplay.RaidLobbiesEnabled)
            {
                builder.Services.AddSingleton<SirocoGateSourceBindings>(sp=>
                {
                    if(!sp.GetRequiredService<ILocalRaidStageCatalog>().TryGetOrdinary(6,out var program))
                        throw new InvalidDataException("Shared gates require their verified ordinary Siroco source");
                    return sp.GetRequiredService<LocalRaidSharedSourceCatalog>().Gates(program)
                        ??throw new InvalidDataException("Missing ordinary gate binding");
                });
                builder.Services.AddSingleton<LocalRaidSharedOzmaNativeBindings>(sp=>
                {
                    if(!sp.GetRequiredService<ILocalRaidStageCatalog>().TryGetOrdinary(7,out var program))
                        throw new InvalidDataException("Shared Ozma requires its prepared ordinary source");
                    return sp.GetRequiredService<LocalRaidSharedSourceCatalog>().OzmaNative(program)
                        ??throw new InvalidDataException("Missing ordinary Ozma native binding");
                });
                builder.Services.AddSingleton<LocalRaidSharedOzmaPersonalBindings>(sp=>
                {
                    if(!sp.GetRequiredService<ILocalRaidStageCatalog>().TryGetOrdinary(7,out var program))
                        throw new InvalidDataException("Shared personal scenes require their prepared ordinary source");
                    return sp.GetRequiredService<LocalRaidSharedSourceCatalog>().OzmaPersonal(program)
                        ??throw new InvalidDataException("Missing ordinary Ozma personal binding");
                });
                builder.Services.AddSingleton<ILocalRaidSourceRewardCatalog>(sp=>
                {
                    var provider=sp.GetRequiredService<PvfResourceProvider>();
                    var catalog=LocalRaidSourceRewardCatalog.CreateSourceRewardV1(provider,sp.GetRequiredService<LocalRaidResourceCatalog>(),
                        sp.GetRequiredService<ILocalRaidStageCatalog>(),new LocalPvfGiftBoxCatalog(provider),gameplay.UnlimitedRaidChallenges,
                        gameplay.GuaranteedGoldRaidCards,gameplay.RaidMaterialMultiplier);
                    catalog.Prepare();return catalog;
                });
                builder.Services.AddSingleton<ILocalRaidBiddingSourceCatalog>(sp=>
                {
                    var catalog=new LocalRaidBiddingSourceCatalog(sp.GetRequiredService<PvfResourceProvider>(),sp.GetRequiredService<ILocalRaidStageCatalog>());
                    catalog.Prepare();return catalog;
                });
                builder.Services.AddSingleton<ILocalRaidSharedRuntimeServices>(sp=>
                {
                    var sources=sp.GetRequiredService<LocalRaidSharedSourceCatalog>();
                    return new LocalRaidSharedSourceServices(sp.GetRequiredService<ILocalRaidStageCatalog>(),
                        sp.GetRequiredService<ILocalRaidDungeonCatalog>(),sources.Forms,sources.Gates,
                        ozmaNative:sources.OzmaNative,ozmaPersonal:sources.OzmaPersonal);
                });
            }
            builder.Services.AddSingleton<ILocalRaidLobbyCatalog>(sp=>
            {
                if(gameplay.RaidLobbiesEnabled)_=sp.GetRequiredService<LocalRaidDungeonCatalog>();
                var catalog=new LocalRaidLobbyCatalog(sp.GetRequiredService<PvfResourceProvider>(),sp.GetRequiredService<LocalRaidResourceCatalog>());
                catalog.Prepare();return catalog;
            });
            }
            builder.Services.AddSingleton(sp=>new LocalOculusRewardCatalog(sp.GetRequiredService<PvfResourceProvider>(),sp.GetRequiredService<LocalPvfItemTemplates>()));
            builder.Services.AddSingleton<ILocalOculusRewardCatalog>(sp=>sp.GetRequiredService<LocalOculusRewardCatalog>());
            builder.Services.AddSingleton(sp=>new LocalExileCatalog(sp.GetRequiredService<PvfResourceProvider>(),gameplay.UnlimitedRaidChallenges));
            builder.Services.AddSingleton<ILocalExileCatalog>(sp=>sp.GetRequiredService<LocalExileCatalog>());
            builder.Services.AddSingleton(sp=>new LocalBlackPurgatoryCatalog(sp.GetRequiredService<PvfResourceProvider>(),gameplay.UnlimitedRaidChallenges));
            builder.Services.AddSingleton<ILocalBlackPurgatoryCatalog>(sp=>sp.GetRequiredService<LocalBlackPurgatoryCatalog>());
            builder.Services.AddSingleton<LocalBlackExileRewardCatalog>();
            builder.Services.AddSingleton<ILocalBlackExileRewardCatalog>(sp=>sp.GetRequiredService<LocalBlackExileRewardCatalog>());
            if(gameplay.ClientDelegatedCombatEnabled)
            {
                builder.Services.AddSingleton(sp=>new LocalDungeonExperienceCatalog(sp.GetRequiredService<PvfResourceProvider>(),gameplay.ExperienceMultiplier));
                builder.Services.AddSingleton<ILocalDungeonExperienceCatalog>(sp=>sp.GetRequiredService<LocalDungeonExperienceCatalog>());
                builder.Services.AddSingleton<ILocalDungeonClearExperienceCatalog>(sp=>sp.GetRequiredService<LocalDungeonExperienceCatalog>());
                builder.Services.AddSingleton(sp=>new LocalDungeonDropCatalog(sp.GetRequiredService<PvfResourceProvider>(),
                    sp.GetRequiredService<LocalPvfItemTemplates>(),sp.GetRequiredService<ILocalWisdomEquipmentCatalog>()));
                builder.Services.AddSingleton(sp=>new LocalWeiyangDropCatalog(sp.GetRequiredService<LocalDungeonDropCatalog>(),sp.GetRequiredService<LocalWeiyangGroundRules>(),
                    staticChests:sp.GetRequiredService<LocalWeiyangStaticChestCatalog>()));
                builder.Services.AddSingleton<ILocalDungeonDropCatalog>(sp=>sp.GetRequiredService<LocalWeiyangDropCatalog>());
                builder.Services.AddSingleton<ILocalDungeonObjectDropCatalog>(sp=>sp.GetRequiredService<LocalDungeonDropCatalog>());
                builder.Services.AddSingleton<ILocalDungeonCompletionRewardCatalog>(sp=>sp.GetRequiredService<LocalDungeonDropCatalog>());
                builder.Services.AddSingleton(sp=>new LocalAwakeningMaterialDropCatalog(
                    sp.GetRequiredService<PvfResourceProvider>(),sp.GetRequiredService<LocalPvfItemTemplates>()));
                builder.Services.AddSingleton<ILocalAwakeningMaterialDropCatalog>(sp=>sp.GetRequiredService<LocalAwakeningMaterialDropCatalog>());
                // Oculus' final Boss is an explicit semiraid reward owner.
                // Keep its equipment source separate from the ordinary
                // dungeon pool so all three PVF modes use the same frozen
                // Wisdom equipment candidates and fallback rates.
                builder.Services.AddSingleton(sp=>new LocalOculusBossEquipmentCatalog(
                    sp.GetRequiredService<PvfResourceProvider>(),sp.GetRequiredService<LocalPvfItemTemplates>()));
                builder.Services.AddSingleton<ILocalOculusBossEquipmentCatalog>(sp=>sp.GetRequiredService<LocalOculusBossEquipmentCatalog>());
                builder.Services.AddSingleton(sp=>new LocalWisdomEquipmentCatalog(sp.GetRequiredService<PvfResourceProvider>(),
                    sp.GetRequiredService<LocalPvfItemTemplates>(),sp.GetRequiredService<LocalOculusBossEquipmentCatalog>()));
                builder.Services.AddSingleton<ILocalWisdomEquipmentCatalog>(sp=>sp.GetRequiredService<LocalWisdomEquipmentCatalog>());
                builder.Services.AddSingleton(sp=>new LocalWatcherEquipmentCatalog(sp.GetRequiredService<PvfResourceProvider>(),
                    sp.GetRequiredService<LocalOculusBossEquipmentCatalog>()));
                builder.Services.AddSingleton<ILocalWatcherEquipmentCatalog>(sp=>sp.GetRequiredService<LocalWatcherEquipmentCatalog>());
                builder.Services.AddSingleton(sp=>new LocalDungeonCardRewardCatalog(sp.GetRequiredService<PvfResourceProvider>(),
                    sp.GetRequiredService<LocalPvfItemTemplates>()));
                builder.Services.AddSingleton<ILocalDungeonCardRewardCatalog>(sp=>sp.GetRequiredService<LocalDungeonCardRewardCatalog>());
                builder.Services.AddSingleton(sp=>new LocalDungeonPaidCardRewardCatalog(sp.GetRequiredService<PvfResourceProvider>(),
                    sp.GetRequiredService<LocalPvfItemTemplates>()));
                builder.Services.AddSingleton(sp=>new LocalGhentPremiumCardRewardCatalog(sp.GetRequiredService<PvfResourceProvider>(),
                    sp.GetRequiredService<LocalPvfItemTemplates>(),sp.GetRequiredService<LocalDungeonPaidCardRewardCatalog>(),challengeOnly:true));
                builder.Services.AddSingleton<ILocalDungeonPaidCardRewardCatalog>(sp=>sp.GetRequiredService<LocalGhentPremiumCardRewardCatalog>());
                builder.Services.AddSingleton(sp=>new LocalGhentSpecialRewardCatalog(sp.GetRequiredService<PvfResourceProvider>(),sp.GetRequiredService<LocalPvfItemTemplates>()));
                builder.Services.AddSingleton<ILocalDungeonSpecialRewardCatalog>(sp=>sp.GetRequiredService<LocalGhentSpecialRewardCatalog>());
                builder.Services.AddSingleton<LocalOperationHopeRewardCatalog>();
                builder.Services.AddSingleton<ILocalOperationHopeRewardCatalog>(sp=>sp.GetRequiredService<LocalOperationHopeRewardCatalog>());
                if(bridge110)
                {
                    builder.Services.AddSingleton<IClient110AdvancedClearCardPlanner>(sp=>
                    {
                        var pvfTemplates=sp.GetRequiredService<LocalPvfItemTemplates>();
                        var bakalOpts=sp.GetService<Client110BakalRaidOptions>();
                        return new Client110AdvancedClearCardPlanner(
                            pvfTemplates,
                            bakalOpts?.EquipmentRewards,
                            ids=>_ = pvfTemplates.Prepare(ids));
                    });
                }
            }
            builder.Services.AddSingleton(sp=>LoadLegacyService(sp,degrade110Legacy,"AdventureDirectory",
                ()=>LocalAdventureDirectoryCatalog.Read(sp.GetRequiredService<PvfResourceProvider>(),sp.GetRequiredService<ILocalProgressionCatalog>()),
                ()=>LocalAdventureDirectory.Empty));
            builder.Services.AddSingleton(sp=>LoadLegacyService(sp,degrade110Legacy,"AradRuntime",
                ()=>LocalAradRuntimeResources.Read(sp.GetRequiredService<PvfResourceProvider>()),EmptyAradRuntimeCatalog));
            builder.Services.AddSingleton(sp=>LoadLegacyService(sp,degrade110Legacy,"AradEconomy",
                ()=>LocalAradEconomyResources.Read(sp.GetRequiredService<PvfResourceProvider>()),EmptyAradEconomyCatalog));
            builder.Services.AddSingleton<ILocalAradRosterProvider,LocalAradRosterProvider>();
            builder.Services.AddSingleton(_=>new LocalPlayerConnections(options.MaximumConnections));
            if (bridge110 && DamageFeed.DirectoryPath() is not null)
                builder.Services.AddHostedService<DungeonDamageService>();
            var channels=LocalChannelCatalog.Read(Path.GetFullPath(gameplay.ChannelScript,root),includeOculus:true,includeSpecialLobbies:true,includeRaids:gameplay.RaidLobbiesEnabled,includeClient110:bridge110);
            builder.Services.AddSingleton(sp=>new LocalEntryModule(sp.GetRequiredService<ILocalEntryStore>(),channels.ChannelScript,
                ()=>sp.GetRequiredService<TcpServer>().GamePort,channels,id=>sp.GetRequiredService<TcpServer>().GameChannelPort(id),raidLobbies:gameplay.RaidLobbiesEnabled,
                adventureDirectory:sp.GetRequiredService<LocalAdventureDirectory>(),
                aradConquest:sp.GetRequiredService<LocalAradConquestCatalog>(),
                client110AutoResumeOrdinaryDungeon:options.Client110AutoResumeOrdinaryDungeon,
                relaxedClient110Channels:bridge110&&!options.Client110StrictEndgameGates));
            builder.Services.AddSingleton(sp=>new LocalDeathLifecycle(sp.GetRequiredService<LocalEntryModule>(),sp.GetRequiredService<ILocalOculusCatalog>(),
                dropSource:gameplay.ClientDelegatedCombatEnabled?sp.GetRequiredService<ILocalDungeonDropCatalog>():null,
                maximumConnections:options.MaximumConnections,raids:sp.GetService<LocalBlackExileModule>(),
                evildomWar:sp.GetRequiredService<LocalEvildomWarHost>(),evildomChallenge:sp.GetRequiredService<LocalEvildomChallengeHost>(),
                guildDungeons:sp.GetService<LocalGuildDungeonModule>(),parties:sp.GetService<LocalPartyWorld>(),
                bakalRaid:bridge110?sp.GetService<Client110BakalRaidModule.Client110BakalRaidCoordinator>():null,
                commerce:bridge110?sp.GetRequiredService<ILocalCommerceCatalog>():null));
            if(gameplay.RaidLobbiesEnabled)
            {
                options.NativeP2pEnabled=true;
                builder.Services.AddSingleton(sp=>new LocalRaidRecruiting(sp.GetRequiredService<ILocalRaidLobbyCatalog>(),
                    sp.GetRequiredService<LocalPlayerConnections>(),options.MaximumConnections,options.SessionQueueCapacity,
                    gameplay.ClientDelegatedCombatEnabled?sp.GetRequiredService<ILocalRaidSharedRuntimeServices>():null));
                builder.Services.AddSingleton(sp=>new LocalRaidRecruitDelivery(sp.GetRequiredService<LocalPlayerConnections>(),
                    sp.GetRequiredService<LocalRaidRecruiting>(),sp.GetRequiredService<LocalDeathLifecycle>(),options.SendQueueCapacity,
                    weeklyMissions:sp.GetService<IClient110ChnWeeklyMissionStore>()));
                builder.Services.AddSingleton<ILocalRaidRewardStore>(sp=>
                {
                    var store=sp.GetRequiredService<MySqlStateStore>();store.BindRaidRewardCatalog(sp.GetRequiredService<ILocalRaidSourceRewardCatalog>());
                    if(gameplay.RaidBiddingPolicy() is {} policy)store.BindRaidBiddingCatalog(sp.GetRequiredService<ILocalRaidBiddingSourceCatalog>(),policy);
                    return store;
                });
                builder.Services.AddSingleton<ILocalRaidBiddingStore>(sp=>(MySqlStateStore)sp.GetRequiredService<ILocalRaidRewardStore>());
                builder.Services.AddSingleton(sp=>new LocalRaidBiddingCoordinator(sp.GetRequiredService<LocalRaidRecruiting>(),
                    sp.GetRequiredService<ILocalRaidBiddingStore>(),options.MaximumConnections));
                builder.Services.AddSingleton<LocalRaidBiddingModule>();
                builder.Services.AddSingleton<ILocalRaidSharedAdmissionStore>(sp=>(MySqlStateStore)sp.GetRequiredService<ILocalRaidRewardStore>());
                builder.Services.AddSingleton(sp=>new LocalRaidSharedAdmissionCoordinator(sp.GetRequiredService<LocalRaidRecruiting>(),
                    sp.GetRequiredService<ILocalEntryStore>(),sp.GetRequiredService<ILocalAssetsStore>(),
                    sp.GetRequiredService<ILocalRaidSharedAdmissionStore>(),options.MaximumConnections));
                builder.Services.AddSingleton(sp=>new LocalRaidSharedRevivalCoordinator(sp.GetRequiredService<LocalRaidRecruiting>(),
                    sp.GetRequiredService<ILocalEntryStore>(),sp.GetRequiredService<ILocalAssetsStore>(),options.MaximumConnections));
                builder.Services.AddSingleton<LocalRaidSharedModule>();
                builder.Services.AddSingleton<LocalRaidSharedRewardCoordinator>();
                builder.Services.AddSingleton<LocalRaidRewardsModule>();
                builder.Services.AddHostedService<LocalRaidSharedClockService>();
            }
            builder.Services.AddSingleton(sp=>new LocalSocialLifecycle(gameplay.RaidLobbiesEnabled
                ?sp.GetRequiredService<LocalRaidRecruitDelivery>():sp.GetRequiredService<LocalDeathLifecycle>(),
                sp.GetRequiredService<LocalPlayerTradeModule>(),()=>sp.GetRequiredService<TcpServer>().OnlineGameContexts(),
                sp.GetRequiredService<LocalGuildCreationModule>(),id=>sp.GetRequiredService<TcpServer>().FindOnlineGameContext(id),
                bakalRaid:sp.GetService<Client110BakalRaidModule.Client110BakalRaidCoordinator>(),
                accountFriendStore:sp.GetService<IClient110AccountFriendStore>()));
        }
        string frameCapture=builder.Configuration["Diagnostics:FrameCapture"] ?? "Full";
        bool errorsOnly=frameCapture switch
        {
            "Full" => false,
            "Errors" => true,
            _ => throw new InvalidOperationException("Diagnostics:FrameCapture must be Full or Errors")
        };
        builder.Services.AddSingleton(_=>new JsonLinesDiagnosticSink(diagnostics,ownedRoot:root));
        builder.Services.AddSingleton<IDiagnosticSink>(sp=>errorsOnly
            ?new FilteringDiagnosticSink(sp.GetRequiredService<JsonLinesDiagnosticSink>(),errorsOnly:true)
            :sp.GetRequiredService<JsonLinesDiagnosticSink>());
        builder.Services.AddSingleton(_=>new LocalPartyWorld(options.MaximumConnections));
        if(gameplay.LocalAccountEnabled)builder.Services.AddSingleton(sp=>new LocalPartyDungeonCoordinator(
            sp.GetRequiredService<LocalPartyWorld>(),sp.GetRequiredService<ILocalEntryStore>(),sp.GetRequiredService<ILocalAssetsStore>(),
            sp.GetRequiredService<ILocalPartyDungeonStore>(),sp.GetRequiredService<ILocalTownRoutes>(),sp.GetRequiredService<ILocalDungeonCatalog>(),
            sp.GetRequiredService<ILocalQuestCatalog>(),luckProvider:gameplay.ClientDelegatedCombatEnabled
                ?()=>sp.GetRequiredService<ILocalDungeonDropCatalog>().LuckPolicy:null,
            guildEventPlannerFactory:gameplay.ClientDelegatedCombatEnabled?(planning,guildPlanning)=>GameplayExecutor(sp,true,raidLobbies:gameplay.RaidLobbiesEnabled,planningAssets:planning,planningGuild:guildPlanning):null,
            guildPartyStore:sp.GetRequiredService<ILocalGuildPartyDungeonStore>(),guildStore:sp.GetRequiredService<ILocalGuildDungeonStore>(),
            guildCatalog:sp.GetRequiredService<ILocalGuildDungeonCatalog>(),
            client110Fame:LocalActorProjection.ResolveClient110Fame,
            specialMaterialItems:sp.GetRequiredService<ILocalItemTemplates>().Get,
            weiyang:gameplay.ClientDelegatedCombatEnabled?new(
                sp.GetRequiredService<ILocalWeiyangDungeonCatalog>(),sp.GetRequiredService<ILocalWeiyangRuntimeCatalog>(),
                sp.GetRequiredService<ILocalWeiyangOddCatalog>(),sp.GetRequiredService<ILocalWeiyangAssetCatalog>()):null));
        if(gameplay.LocalAccountEnabled)
        {
            builder.Services.AddSingleton(sp=>new LocalEvildomWarCoordinator(sp.GetRequiredService<LocalPartyWorld>(),
                sp.GetRequiredService<ILocalEntryStore>(),sp.GetRequiredService<ILocalAssetsStore>(),
                sp.GetRequiredService<ILocalEvildomWarStore>(),sp.GetRequiredService<ILocalEvildomWarCatalog>(),
                combat:gameplay.ClientDelegatedCombatEnabled?new(sp.GetRequiredService<ILocalQuestCatalog>(),
                    sp.GetRequiredService<ILocalProgressionCatalog>(),sp.GetRequiredService<ILocalDungeonExperienceCatalog>(),
                    sp.GetRequiredService<ILocalSkillCatalog>(),sp.GetRequiredService<ILocalItemTemplates>().Get):null,
                rewards:sp.GetRequiredService<ILocalEvildomWarRewardCatalog>()));
            builder.Services.AddSingleton(sp=>new LocalEvildomWarHost(sp.GetRequiredService<LocalPartyWorld>(),
                sp.GetRequiredService<LocalEvildomWarCoordinator>(),sp.GetRequiredService<ILocalAssetsStore>()));
            builder.Services.AddSingleton(sp=>new LocalEvildomChallengeCoordinator(sp.GetRequiredService<LocalPartyWorld>(),
                sp.GetRequiredService<ILocalEntryStore>(),sp.GetRequiredService<ILocalAssetsStore>(),sp.GetRequiredService<ILocalEvildomChallengeStore>(),
                sp.GetRequiredService<ILocalEvildomChallengeCatalog>(),sp.GetRequiredService<ILocalQuestCatalog>(),sp.GetRequiredService<ILocalItemTemplates>().Get,
                clientCombatEnabled:gameplay.ClientDelegatedCombatEnabled));
            builder.Services.AddSingleton(sp=>new LocalEvildomChallengeHost(sp.GetRequiredService<LocalPartyWorld>(),sp.GetRequiredService<LocalEvildomChallengeCoordinator>()));
        }
        if(gameplay.LocalAccountEnabled&&gameplay.ClientDelegatedCombatEnabled)
        {
            builder.Services.AddSingleton(sp=>new LocalGuildDungeonModule(sp.GetRequiredService<LocalPartyDungeonCoordinator>(),
                sp.GetRequiredService<ILocalGuildDungeonStore>(),sp.GetRequiredService<ILocalGuildDungeonCatalog>(),sp.GetRequiredService<ILocalQuestCatalog>()));
            builder.Services.AddSingleton(sp=>new LocalExileCoordinator(sp.GetRequiredService<LocalPartyWorld>(),
                sp.GetRequiredService<ILocalEntryStore>(),sp.GetRequiredService<ILocalAssetsStore>(),sp.GetRequiredService<ILocalExileStore>(),
                sp.GetRequiredService<ILocalExileCatalog>(),planning=>GameplayExecutor(sp,true,raidLobbies:gameplay.RaidLobbiesEnabled,planningAssets:planning),
                peerReady:LocalPartyPeerState.Ready,rewardCatalog:sp.GetRequiredService<ILocalBlackExileRewardCatalog>()));
            builder.Services.AddSingleton(sp=>new LocalBlackPurgatoryCoordinator(sp.GetRequiredService<LocalPartyWorld>(),
                sp.GetRequiredService<ILocalEntryStore>(),sp.GetRequiredService<ILocalAssetsStore>(),sp.GetRequiredService<ILocalBlackPurgatoryStore>(),
                sp.GetRequiredService<ILocalBlackPurgatoryCatalog>(),planning=>GameplayExecutor(sp,true,raidLobbies:gameplay.RaidLobbiesEnabled,planningAssets:planning),
                rewardCatalog:sp.GetRequiredService<ILocalBlackExileRewardCatalog>()));
            builder.Services.AddSingleton<LocalBlackExileModule>();
        }
        builder.Services.AddSingleton(sp=>RouteRegistry.Foundation(gameplay.LocalAccountEnabled
                ? GameplayRoutes.Create(sp,gameplay.ClientDelegatedCombatEnabled,gameplay.RaidLobbiesEnabled,client110Bridge:bridge110)
                : CounterModule.Routes(testModules.CounterEnabled).Concat(AdjustmentModule.Routes(testModules.SharedBoundaryEnabled)),preserveEntryEvidence:!gameplay.LocalAccountEnabled));
        builder.Services.AddSingleton(sp=>new TcpServer(options,sp.GetRequiredService<RouteRegistry>(),
            sp.GetRequiredService<IDiagnosticSink>(),sp.GetRequiredService<ILogger<TcpServer>>(),gameplay.LocalAccountEnabled
                ? ()=>sp.GetRequiredService<LocalGmOperatorService>().Register(new GameSession(options.SessionQueueCapacity,GameplayExecutor(sp,gameplay.ClientDelegatedCombatEnabled,gameplay.RaidLobbiesEnabled)))
                : testModules.CounterEnabled
                ? ()=>new GameSession(options.SessionQueueCapacity,testModules.SharedBoundaryEnabled
                    ? new AdjustmentExecutor(sp.GetRequiredService<ICounterStore>(),sp.GetRequiredService<IAdjustmentStore>())
                    : new CounterExecutor(sp.GetRequiredService<ICounterStore>())) : null,
            gameplay.LocalAccountEnabled ? sp.GetRequiredService<LocalSocialLifecycle>() : null,runId:runtimeLog!.RunId,
            nativePartyNotices:gameplay.LocalAccountEnabled&&gameplay.NativePartyNotices,nativeChannelInformation:gameplay.LocalAccountEnabled,
            skillCatalog:gameplay.LocalAccountEnabled?sp.GetRequiredService<ILocalSkillCatalog>():null,
            petNames:gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalPetNameCatalog>():null,
            cloudAdmission:cloudAdmission,
            partyWorld:gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalPartyWorld>():null,
            partyDungeons:gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalPartyDungeonCoordinator>():null,
#if !CLIENT110_ONLY
            cloudDirectAdmission:cloudDirectAdmission,
            nativeTownProfile140:!bridge110&&gameplay.NativeTownProfile140,
            socialTownPresence:!bridge110&&gameplay.LocalAccountEnabled,
            adventureDirectory:!bridge110&&gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalEntryModule>().AdventureDirectory:null,
            evildomWar:!bridge110&&gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalEvildomWarHost>():null,
            evildomChallenge:!bridge110&&gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalEvildomChallengeHost>():null,
#endif
            raids:sp.GetService<LocalBlackExileModule>(),
            playerConnections:gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalPlayerConnections>():null,
            expertShops:gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalExpertJobShopModule>():null,
            aradConquest:gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalAradConquestService>():null,
            client110DirectAdmission:sp.GetService<Client110DirectAdmission>(),
            client110AvatarActions:bridge110&&gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalUniqueAvatarActionCatalog>():null,
            client110Fate:bridge110&&gameplay.LocalAccountEnabled?sp.GetRequiredService<ILocalFateCatalog>():null,
            bakalRaid:bridge110?sp.GetService<Client110BakalRaidModule.Client110BakalRaidCoordinator>():null));
        builder.Services.AddSingleton<IHostedService>(sp=>new FoundationService(sp.GetRequiredService<TcpServer>(),sp.GetRequiredService<IStateStore>(),
            sp.GetRequiredService<IResourceProvider>(),sp.GetRequiredService<IHostApplicationLifetime>(),sp.GetRequiredService<ILogger<FoundationService>>(),probe,stop,
            testModules.CounterEnabled ? sp.GetRequiredService<ICounterStore>() : null,
            testModules.SharedBoundaryEnabled ? sp.GetRequiredService<IAdjustmentStore>() : null,
            gameplay.LocalAccountEnabled ? sp.GetRequiredService<ILocalEntryStore>() : null,
            gameplay.LocalAccountEnabled ? sp.GetRequiredService<LocalCharacterTemplates>() : null,root,
            gameplay.LocalAccountEnabled ? sp.GetRequiredService<LocalTownRoutes>() : null,
            gameplay.LocalAccountEnabled ? sp.GetRequiredService<ILocalDungeonCatalog>() : null,
            gameplay.LocalAccountEnabled ? sp.GetRequiredService<LocalSkillCatalog>() : null,
            gameplay.LocalAccountEnabled ? sp.GetRequiredService<LocalProgressionCatalog>() : null,
            gameplay.LocalAccountEnabled ? sp.GetRequiredService<LocalQuestCatalog>() : null,
            gameplay.LocalAccountEnabled ? sp.GetRequiredService<LocalCommerceCatalog>() : null,
            gameplay.LocalAccountEnabled ? sp.GetRequiredService<LocalPvfItemTemplates>() : null,runtimeLog,
            gameplay.ClientDelegatedCombatEnabled ? sp.GetRequiredService<LocalDungeonExperienceCatalog>() : null,
            gameplay.ClientDelegatedCombatEnabled ? sp.GetRequiredService<LocalDungeonDropCatalog>() : null,
            gameplay.ClientDelegatedCombatEnabled ? sp.GetRequiredService<LocalAwakeningMaterialDropCatalog>() : null,
            gameplay.ClientDelegatedCombatEnabled ? sp.GetRequiredService<LocalOculusBossEquipmentCatalog>() : null,
            gameplay.ClientDelegatedCombatEnabled ? sp.GetRequiredService<LocalDungeonCardRewardCatalog>() : null,
            gameplay.ClientDelegatedCombatEnabled ? sp.GetRequiredService<LocalDungeonPaidCardRewardCatalog>() : null,
            gameplay.ClientDelegatedCombatEnabled ? sp.GetRequiredService<LocalGhentPremiumCardRewardCatalog>() : null,
            gameplay.LocalAccountEnabled ? sp.GetRequiredService<LocalPlayerMailPolicy>() : null,
            gameplay.LocalAccountEnabled ? sp.GetRequiredService<LocalCashAvatarCatalog>() : null,
            gameplay.LocalAccountEnabled ? sp.GetRequiredService<LocalFateCatalog>() : null,
            gameplay.LocalAccountEnabled ? sp.GetRequiredService<LocalFateExchangeCatalog>() : null,
            gameplay.LocalAccountEnabled ? sp.GetRequiredService<LocalFateRewardBoxCatalog>() : null,
            gameplay.LocalAccountEnabled ? sp.GetRequiredService<LocalArcadeCatalog>() : null,
            gameplay.LocalAccountEnabled ? sp.GetRequiredService<LocalEquipmentCraftCatalog>() : null,
            gameplay.ClientDelegatedCombatEnabled ? sp.GetRequiredService<LocalGhentSpecialRewardCatalog>() : null,
            gameplay.LocalAccountEnabled ? sp.GetRequiredService<LocalOculusCatalog>() : null,
            gameplay.LocalAccountEnabled ? sp.GetRequiredService<LocalOculusRewardCatalog>() : null,
            gameplay.LocalAccountEnabled && sp.GetRequiredService<LocalGmPolicy>().CanUse(LocalAccountSnapshot.LocalAccount),
            gameplay.LocalAccountEnabled ? sp.GetRequiredService<LocalPvfRandomBoxCatalog>() : null,
            gameplay.LocalAccountEnabled ? sp.GetRequiredService<LocalPvfAncientHeroLuckyBoxCatalog>() : null,
             disguises:gameplay.LocalAccountEnabled ? sp.GetRequiredService<LocalDisguiseCatalog>() : null,
             characterRenames:gameplay.LocalAccountEnabled ? sp.GetRequiredService<LocalPvfCharacterRenameCatalog>() : null,
             containerCoupons:gameplay.LocalAccountEnabled ? sp.GetRequiredService<LocalPvfContainerCouponCatalog>() : null,
             cargoStageGifts:gameplay.LocalAccountEnabled ? sp.GetRequiredService<LocalPvfCargoStageGiftCatalog>() : null,
             wisdomEquipment:gameplay.ClientDelegatedCombatEnabled?sp.GetRequiredService<LocalWisdomEquipmentCatalog>():null,
             rental:gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalWeaponRentalCatalog>():null,
             watcherEquipment:gameplay.ClientDelegatedCombatEnabled?sp.GetRequiredService<LocalWatcherEquipmentCatalog>():null,
             operationHopeRewards:gameplay.ClientDelegatedCombatEnabled?sp.GetRequiredService<LocalOperationHopeRewardCatalog>():null,
             tutorials:gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalTutorialCatalog>():null,
             databaseId:database.DatabaseId,pvfSha256:pvfSha256,
             midsummer2021:gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalMidsummer2021Catalog>():null,
             mileageResources:gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalMileageResources>():null,
             backgroundResources:gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalBackgroundResources>():null,
             weiyangOdd:gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalWeiyangOddCatalog>():null,
             weiyangAssets:gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalWeiyangAssetCatalog>():null,
             weiyangRuntime:gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalWeiyangRuntimeCatalog>():null,
             weiyangBoxes:gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalWeiyangCompassBoxCatalog>():null,
             weiyangGround:gameplay.ClientDelegatedCombatEnabled?sp.GetRequiredService<LocalWeiyangGroundRules>():null,
             expertJobs:gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalExpertJobCatalog>():null,
             weiyangChests:gameplay.ClientDelegatedCombatEnabled?sp.GetRequiredService<LocalWeiyangStaticChestCatalog>():null,
             evildomWar:gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalEvildomWarCatalog>():null,
             evildomChallenge:gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalEvildomChallengeCatalog>():null,
             evildomRewards:gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalEvildomWarRewardCatalog>():null,
             auctions:gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalAuctionCatalog>():null,
             guilds:gameplay.LocalAccountEnabled?sp.GetRequiredService<ILocalGuildCatalog>():null,
             guildCargo:gameplay.LocalAccountEnabled?sp.GetRequiredService<ILocalGuildCargoPolicy>():null,
             guildGrowth:gameplay.LocalAccountEnabled?sp.GetRequiredService<ILocalGuildGrowthCatalog>():null,
             guildDungeons:gameplay.LocalAccountEnabled?sp.GetRequiredService<ILocalGuildDungeonCatalog>():null,
             exile:gameplay.ClientDelegatedCombatEnabled?sp.GetRequiredService<LocalExileCatalog>():null,
             purgatory:gameplay.ClientDelegatedCombatEnabled?sp.GetRequiredService<LocalBlackPurgatoryCatalog>():null,
             blackExileRewards:gameplay.ClientDelegatedCombatEnabled?sp.GetRequiredService<LocalBlackExileRewardCatalog>():null,

             raidRecovery:gameplay.RaidLobbiesEnabled?token=>RecoverRaidStartupAsync(sp,token):null,
             runeSynthesis:gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalRuneSynthesisCatalog>():null,
             runeReconfiguration:gameplay.LocalAccountEnabled?sp.GetRequiredService<LocalRuneReconfigurationCatalog>():null,
             client110Supplemental:BindClient110BridgeGlobals(sp,bridge110,options.Client110StrictEndgameGates)));
        if(gameplay.LocalAccountEnabled)builder.Services.AddSingleton<IHostedService>(sp=>sp.GetRequiredService<LocalGmOperatorService>());
        if(gameplay.LocalAccountEnabled)builder.Services.AddSingleton<IHostedService,LocalAuctionExpiryService>();
        if(gameplay.LocalAccountEnabled)
        {
            builder.Services.AddHostedService<OfflineReceiptArchiveService>();
            builder.Services.AddHostedService<IdleStorageCacheService>();
        }
    }

    private static bool CanCompleteHardSiroco(IServiceProvider sp)
    {
        try
        {
            return sp.GetRequiredService<ILocalRaidLobbyCatalog>().Get(6) is { ChannelType: 67, HardEntryCosts.IsDefaultOrEmpty: false }
                && sp.GetRequiredService<ILocalRaidStageCatalog>().TryGet(6, LocalRaidMode.Hard, out _)
                && sp.GetRequiredService<ILocalRaidSourceRewardCatalog>().Get(6, LocalRaidMode.Hard) is { UnavailableReason: null, Phases.IsDefaultOrEmpty: false };
        }
        catch (InvalidDataException)
        {
            // A catalog can supply ordinary raids without a complete hard-mode source.
            return false;
        }
    }

    private static Client110SupplementalCatalog BindClient110BridgeGlobals(IServiceProvider sp,bool bridge110,bool strictEndgameGates)
    {
        if (sp.GetService<ILocalSkillCatalog>() is { } gmSkills && sp.GetService<ILocalProgressionCatalog>() is { } gmProgression)
        {
            LocalGmMaintenanceRules.JobChangeResolver = (character, targetJob, targetGrow) =>
            {
                if (!character.Gameplay.Initialized || character.Level == 0
                    || character.Level > gmProgression.EffectiveMaxLevel
                    || targetJob > gmSkills.MaxJob || targetJob is 9 or 10)
                    throw new InvalidDataException("角色或目标职业不支持转职");
                byte currentGrow = character.Gameplay.Progression.GrowType;
                LocalGameplayProfile nextProfile;
                bool sameBranchStage = targetJob == character.Job && currentGrow != 0
                    && (currentGrow >> 4) == (targetGrow >> 4) && (targetGrow & 15) is >= 1 and <= 5;
                if (sameBranchStage)
                {
                    if (currentGrow == targetGrow)
                        throw new InvalidDataException("目标转职与当前一致");
                    nextProfile = LocalClassReplacementSkills.Replace(character.Job, character.Level,
                        character.Gameplay, targetGrow, gmSkills);
                }
                else
                {
                    nextProfile = LocalClassReplacementSkills.SwitchJob(character.Job, targetJob,
                        character.Level, character.Gameplay, targetGrow, gmSkills);
                }
                var stats = gmProgression.Growth(targetJob, character.Level, targetGrow, character.Stats);
                return character with { Job = targetJob, Gameplay = nextProfile, Stats = stats };
            };
            LocalGmMaintenanceRules.LevelChangeResolver = (character, targetLevel) =>
            {
                byte maxLevel = gmProgression.EffectiveMaxLevel;
                if (!character.Gameplay.Initialized || character.Level == 0 || character.Level > maxLevel
                    || targetLevel == 0 || targetLevel > maxLevel)
                    throw new InvalidDataException("角色或目标等级无效");
                if (targetLevel == character.Level)
                    throw new InvalidDataException("目标等级与当前等级一致，无需调整");
                var progression = character.Gameplay.Progression;
                byte grow = progression.GrowType;
                ulong experience = targetLevel <= 1 ? 0 : checked((ulong)gmProgression.ThresholdForNext((byte)(targetLevel - 1)));
                long sp = progression.Sp, tp = progression.Tp;
                if (targetLevel > character.Level)
                {
                    for (int level = character.Level + 1; level <= targetLevel; level++)
                    {
                        sp += gmProgression.SkillPointsAtLevel(checked((byte)level));
                        tp += gmProgression.TraitPointsAtLevel(checked((byte)level));
                    }
                }
                else
                {
                    for (int level = targetLevel + 1; level <= character.Level; level++)
                    {
                        sp -= gmProgression.SkillPointsAtLevel(checked((byte)level));
                        tp -= gmProgression.TraitPointsAtLevel(checked((byte)level));
                    }
                    sp = Math.Max(0, sp);
                    tp = Math.Max(0, tp);
                }
                if (sp > ushort.MaxValue || tp > ushort.MaxValue)
                    throw new InvalidDataException("等级调整后 SP/TP 超出原生上限");
                var profile = character.Gameplay with
                {
                    Progression = progression with { Experience = experience, Sp = (ushort)sp, Tp = (ushort)tp }
                };
                if (targetLevel > character.Level)
                {
                    try { profile = LocalSkillsRules.Advance(character.Job, targetLevel, profile, grow, gmSkills); }
                    catch (Exception error) when (error is InvalidOperationException or InvalidDataException)
                    { throw new InvalidDataException("等级调整时技能进阶失败：" + error.Message); }
                }
                var stats = gmProgression.Growth(character.Job, targetLevel, grow, character.Stats);
                var next = character with { Level = targetLevel, Stats = stats, Gameplay = profile };
                string summary = $"等级 {character.Level}->{targetLevel}（经验 {progression.Experience}->{experience}，SP/TP {progression.Sp}/{progression.Tp}->{sp}/{tp}）";
                return (next, summary);
            };
        }
        if (sp.GetService<ILocalCollectBoxes>() is { } gmCollectBoxes && sp.GetService<ILocalItemTemplates>() is { } gmItems)
        {
            LocalGmMaintenanceRules.CollectBoxFillResolver = (character, now) =>
            {
                var existing = character.Gameplay.CollectBox ?? LocalCollectBoxState.Empty;
                var beads = ImmutableArray.CreateBuilder<LocalCollectBoxBead>();
                int filledBoxes = 0;
                foreach (var box in gmCollectBoxes.Boxes.Where(b => b.Enabled))
                {
                    filledBoxes++;
                    for (int pos = 0; pos < box.Slots.Length; pos++)
                    {
                        int rawId = box.Slots[pos];
                        if (rawId <= 0) continue;
                        uint tid = checked((uint)rawId);
                        var template = gmItems.Get(tid);
                        if (template is null || template.Kind != LocalItemKind.Stackable) continue;
                        ushort slot = checked((ushort)Math.Min(template.FirstBagSlot + pos, template.LastBagSlot));
                        // 收集箱宝珠是角色档案里的持久实例，必须有稳定且唯一的实例 ID：
                        // 留 Guid.Empty 会被存档层判定为“待物化资产”并重新分配 GUID，
                        // 导致维护后的候选角色与落库角色不一致而被校验拒绝。
                        var row = new LocalItemAsset(Guid.NewGuid(), template, 1, 0, slot,
                            new LocalItemAttributes(0, 0), new byte[119].ToImmutableArray(), ImmutableArray<byte>.Empty);
                        beads.Add(new LocalCollectBoxBead(box.Index, checked((byte)pos), row));
                    }
                }
                if (filledBoxes == 0 || beads.Count == 0)
                    throw new InvalidDataException("当前没有可用的收集箱页签或宝珠配置");
                byte selected = existing.Selected;
                if (!gmCollectBoxes.Boxes.Any(b => b.Enabled && b.Index == selected))
                    selected = gmCollectBoxes.Boxes.Where(b => b.Enabled).Max(b => b.Index);
                var profile = character.Gameplay with
                {
                    CollectBox = new LocalCollectBoxState(selected, beads.ToImmutable())
                };
                LocalCollectBoxRules.ValidateState(profile.CollectBox);
                return (profile, $"收集箱已填满：{filledBoxes} 个页签共 {beads.Count} 颗宝珠（当前展示页签 {selected}）");
            };
        }
        if (sp.GetService<LocalRuneSynthesisCatalog>() is { } gmRunes)
        {
            LocalGmMaintenanceRules.TalismanRuneFillResolver = (character, now) =>
            {
                if (gmRunes.Candidates.IsEmpty) gmRunes.Prepare();
                var candidates = gmRunes.Candidates;
                byte grow = character.Job is 9 or 10 ? (byte)0 : (byte)(character.Gameplay.Progression.GrowType & 15);
                var rows = character.Gameplay.SpecialAssets.Items.ToList();
                var occupied = rows.Select(r => (r.Location, r.Slot)).ToHashSet();
                var usedTalismanSkills = rows
                    .Where(r => r.Location == 3 && r.Slot is >= 34 and <= 36 && r.Template.Kind == LocalSpecialItemKind.RuneTotem)
                    .Select(r => r.Template.Rune?.SkillIndex ?? 0).Where(x => x > 0).ToHashSet();
                var freeTalismanSlots = Enumerable.Range(34, 3).Select(i => (ushort)i)
                    .Where(slot => !occupied.Contains(((byte)3, slot))).ToList();
                var talismans = candidates
                    .Where(c => c.Product.Template.Kind == LocalSpecialItemKind.RuneTotem
                        && c.Job == character.Job && c.GrowType == grow && c.Rarity == 3
                        && !usedTalismanSkills.Contains(c.SkillIndex))
                    .GroupBy(c => c.SkillIndex)
                    .Select(g => g.OrderByDescending(c => c.Group).ThenByDescending(c => c.TemplateId).First())
                    .OrderBy(c => c.SkillIndex)
                    .Take(freeTalismanSlots.Count)
                    .ToArray();
                if (talismans.Length == 0 && usedTalismanSkills.Count == 0)
                    throw new InvalidDataException("当前职业暂无可发放的神器护石（转职后或该职业未配置护石符文）");

                void AddRow(LocalSpecialAssetGrant grant, byte location, ushort slot)
                {
                    occupied.Add((location, slot));
                    rows.Add(new LocalSpecialAsset(Guid.Empty, grant.Template, location, slot, grant.Attributes, grant.Core153,
                        grant.Avatar, grant.Pet, grant.Artifact) { Rune = grant.Rune, RuneStone = grant.RuneStone });
                }
                ushort NextBagSlot(ushort first, ushort last)
                {
                    for (ushort slot = first; slot <= last; slot++)
                        if (!occupied.Contains(((byte)46, slot))) return slot;
                    throw new InvalidDataException("护石/符文背包已满，无法放置剩余奖励");
                }
                bool JobOk(LocalSpecialTemplate tpl) => tpl.UsableJobs != 0
                    && (character.Job < 16 ? (tpl.UsableJobs & (1 << character.Job)) != 0 : tpl.UsableJobs == ushort.MaxValue);

                int equippedTalismans = 0, equippedRunes = 0, bagItems = 0;
                for (int i = 0; i < talismans.Length; i++)
                {
                    var talisman = talismans[i];
                    ushort slot = freeTalismanSlots[i];
                    var campChoices = candidates
                        .Where(c => c.Product.Template.Kind == LocalSpecialItemKind.RuneStone
                            && c.Job == character.Job && c.GrowType == grow
                            && c.SkillIndex == talisman.SkillIndex && c.Rarity == 3
                            && c.Product.Template.RuneStone is not null)
                        .GroupBy(c => c.Product.Template.RuneStone!.Camp)
                        .Select(g => g.OrderByDescending(c => c.TemplateId).First())
                        .OrderBy(c => c.Product.Template.RuneStone!.Camp)
                        .Select(c => c.Product.Template.RuneStone!.Camp)
                        .ToArray();
                    var grant = campChoices.Length >= 3
                        ? LocalGiftSpecialRewards.Create(talisman.Product, 0, now, qualitySeed: 1,
                            runeSelection: new Serve100.Game.LocalGiftBoxRuneSelection(talisman.Product.Template.TemplateId,
                                campChoices[0], campChoices[1], campChoices[2]))
                        : LocalGiftSpecialRewards.Create(talisman.Product, 0, now, qualitySeed: 1);
                    if (character.Level >= grant.Template.MinimumLevel && JobOk(grant.Template))
                    {
                        AddRow(grant, 3, slot);
                        equippedTalismans++;
                    }
                    else
                    {
                        AddRow(grant, 46, NextBagSlot(0, 79));
                        bagItems++;
                    }
                }

                var wornTalismans = rows
                    .Where(r => r.Location == 3 && r.Slot is >= 34 and <= 36 && r.Template.Kind == LocalSpecialItemKind.RuneTotem
                        && r.Template.Rune is not null)
                    .ToArray();
                foreach (var talisman in wornTalismans)
                {
                    ushort slot = talisman.Slot;
                    uint skillIndex = talisman.Template.Rune!.SkillIndex;
                    int groupStart = 320 + 3 * (slot - 34);
                    var usedCamps = new HashSet<byte>();
                    var freeSockets = new List<ushort>(3);
                    for (int j = 0; j < 3; j++)
                    {
                        ushort socket = (ushort)(groupStart + j);
                        var existing = rows.FirstOrDefault(r => r.Location == 46 && r.Slot == socket);
                        if (existing is null) freeSockets.Add(socket);
                        else if (existing.Template.RuneStone is { } stoneDetail) usedCamps.Add(stoneDetail.Camp);
                    }
                    if (freeSockets.Count == 0) continue;
                    var stones = candidates
                        .Where(c => c.Product.Template.Kind == LocalSpecialItemKind.RuneStone
                            && c.Job == character.Job && c.GrowType == grow
                            && c.SkillIndex == skillIndex && c.Rarity == 3
                            && c.Product.Template.RuneStone is { } st && !usedCamps.Contains(st.Camp))
                        .GroupBy(c => c.Product.Template.RuneStone!.Camp)
                        .Select(g => g.OrderByDescending(c => c.TemplateId).First())
                        .OrderBy(c => c.Product.Template.RuneStone!.Camp)
                        .Take(freeSockets.Count)
                        .ToArray();
                    int socketIndex = 0;
                    foreach (var stone in stones)
                    {
                        var grant = LocalGiftSpecialRewards.Create(stone.Product, 0, now);
                        if (socketIndex < freeSockets.Count
                            && character.Level >= grant.Template.MinimumLevel && JobOk(grant.Template))
                        {
                            AddRow(grant, 46, freeSockets[socketIndex++]);
                            equippedRunes++;
                        }
                        else
                        {
                            AddRow(grant, 46, NextBagSlot(80, 319));
                            bagItems++;
                        }
                    }
                }
                if (equippedTalismans == 0 && equippedRunes == 0 && bagItems == 0)
                    throw new InvalidDataException("护石与符文已全部穿戴，无需补充");
                var profile = character.Gameplay with
                {
                    SpecialAssets = character.Gameplay.SpecialAssets with { Items = rows.ToImmutableArray() }
                };
                LocalSpecialAssetsRules.ValidateSpecialTransition(character.Gameplay, profile, allowPendingRuneEquip: true);
                string summary = $"护石符文已自动穿戴：新增 {equippedTalismans} 个神器护石、补满 {equippedRunes} 个灿烂符文"
                    + (bagItems > 0 ? $"，另有 {bagItems} 件放入背包" : "");
                return (profile, summary);
            };
        }
        if(bridge110)
        {
            var fameCatalog=sp.GetRequiredService<Client110FameCatalog>();
            var collectBoxes=sp.GetService<ILocalCollectBoxes>();
            var festival=sp.GetService<Client110FestivalCatalog>()??Client110FestivalCatalog.Empty;
            var growthCatalog=sp.GetService<ILocalClient110GrowthCatalog>();
            var petHatches=sp.GetService<ILocalPetHatchCatalog>();
            LocalActorProjection.Client110FameResolver=(account,character,assets)=>
                fameCatalog.ComputeFame(account,character,assets,collectBoxes);
            LocalActorProjection.Client110GrowthCatalogResolver=()=>growthCatalog;
            LocalActorProjection.Client110PetHatchCatalogResolver=()=>petHatches;
            LocalActorProjection.Client110FlagCatalog=sp.GetService<Client110AccountFlagCatalog>();
            LocalActorProjection.Client110ActiveCollectBoxResolver=account=>
                Client110FestivalItemsModule.ActiveCollectBox(account,festival,collectBoxes,DateTimeOffset.UtcNow);

            if(!strictEndgameGates && sp.GetService<LocalTownRoutes>() is {} townRoutes)
            {
                townRoutes.RelaxedClient110QuestGates=true;
                Client110QuestsCommerceModule.TownUnlockQuestIdsResolver=level=>townRoutes.CollectUnlockQuestIds(level);
            }
        }
        return sp.GetRequiredService<Client110SupplementalCatalog>();
    }

    private static T LoadLegacyService<T>(IServiceProvider sp,bool degrade,string serviceName,Func<T> load,Func<T> fallback)
    {
        if(!degrade)return load();
        try{return load();}
        catch(Exception ex) when (ex is InvalidDataException or FileNotFoundException or InvalidOperationException)
        {
            sp.GetService<ILoggerFactory>()?.CreateLogger("Serve100.Host.Services")
                .LogWarning("Client110LegacyServiceDegraded Service={Service} Reason={Reason}",serviceName,ex.Message);
            return fallback();
        }
    }

    private static void PrepareLegacyService(IServiceProvider sp,bool degrade,string serviceName,Action prepare)
    {
        if(!degrade){prepare();return;}
        try{prepare();}
        catch(Exception ex) when (ex is InvalidDataException or FileNotFoundException or InvalidOperationException)
        {
            sp.GetService<ILoggerFactory>()?.CreateLogger("Serve100.Host.Services")
                .LogWarning("Client110LegacyServiceDegraded Service={Service} Reason={Reason}",serviceName,ex.Message);
        }
    }

    private static LocalAradConquestCatalog EmptyAradConquestCatalog()=>new(
        ImmutableSortedDictionary<int,LocalAradConquestZone>.Empty,
        ImmutableSortedDictionary<int,int>.Empty,
        ImmutableArray<int>.Empty,
        ImmutableArray<byte>.Empty,
        ImmutableDictionary<(byte Job,byte Grow),ImmutableArray<byte>>.Empty,
        0,0,0,0);

    private static LocalAradRuntimeCatalog EmptyAradRuntimeCatalog()=>new(
        ImmutableDictionary<int,LocalAradRegion>.Empty,0,
        ImmutableArray<byte>.Empty,
        ImmutableDictionary<(byte Job,byte Grow),ImmutableArray<byte>>.Empty,
        ImmutableDictionary<int,int>.Empty,
        ImmutableDictionary<int,(decimal Normal,decimal Hard)>.Empty,
        0m,
        ImmutableArray<decimal>.Empty,
        ImmutableDictionary<int,int>.Empty,
        ImmutableArray<int>.Empty,
        ImmutableArray<int>.Empty,
        0u,0,
        ImmutableArray<int>.Empty,0,0);

    private static LocalAradEconomyCatalog EmptyAradEconomyCatalog()=>new(
        ImmutableArray<ImmutableArray<uint>>.Empty,
        ImmutableArray<int>.Empty,
        ImmutableArray<uint>.Empty,
        ImmutableArray<LocalAradRecruitCandidate>.Empty,
        ImmutableArray<LocalAradRecruitCandidate>.Empty,
        ImmutableArray<LocalAradRecruitChoice>.Empty,
        0u,0u,0u,
        ImmutableArray<LocalAradLevelReward>.Empty);
}
