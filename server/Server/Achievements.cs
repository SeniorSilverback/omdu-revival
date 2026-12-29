// SPDX-License-Identifier: GPL-3.0-or-later
// Part of OMDU Revival. Free software: see LICENSE.txt.
//
// Achievements. Names and descriptions come from the Dashboard's own text
// (Achievements.Achievement_<id>_Name/_Desc), so an achievement's GUID is its id there, and the icons
// are the sprites of the Dashboard's AchievementIcons atlas. Of the Sabotage achievements only
// "Sabotage 101" (unlocks the Sabotage tab) is in so far; the rest come with Sabotage results.
//
// Progress is worked out from what the server knows: the player's records (stars, traps, parts,
// heroes, logins, chests) and the in-match counters the game reports at the end of each match
// (MatchStats), plus the game's own achievement counters (its feattasks, which the hook writes into
// the match log as OMDU-TASK lines): kills by minion type, hero ability counts and the like.
//
// Rewards: the titles named in the descriptions are locked until earned and arrive in the inbox.
// The avatars and backgrounds those descriptions mention aren't named anywhere in the game files,
// so they aren't given yet.
//
// SteamAchievementID is left empty on purpose: the Dashboard unlocks the real Steam achievement
// for every completed achievement that has one.
using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OMDU.Server;

public static class Achievements
{
    public const uint TaskId = 1;
    public const ulong SabotageUnlockId = 1121;

    public enum Track
    {
        None,               // not trackable yet (shown, stays at 0)
        Prologue, TierUnlocked,
        ThreeStarTier, FiveStarAll, TotalStars,
        TrapTier2, TrapsTier7, PartsInTraps, ThreePartsInTrap,
        StarterHeroWins, LoginDays, ChestsOpened, SabotageCardUse,
        ChallengeWins, ChallengeStars,   // weekly challenges: wins, best stars added up
        EndlessWaves,                    // most waves defeated in one Endless match
        ChaosWins,                       // Chaos Trial tiers won
        AccountLevel,                    // account level reached (Arg)
        SabotageWins,                    // Sabotage matches won
        SabotageRank,                    // Sabotage rank reached (Arg: 0 = Bronze 5 ... 24 = Diamond 1)
        Lifetime,           // a lifetime in-match counter (Stat)
        BestInMatch,        // highest value of Stat in a single match (optionally as Hero)
        HeroLifetime,       // lifetime total of Stat in matches played as Hero
    }

    public sealed record Def(ulong Id, eAchievementCategory Category, string Icon, ulong Target,
                             Track Track = Track.None, string Stat = null, string Hero = null, uint Arg = 0, ulong Title = 0,
                             uint Chest = 0,    // Chest: a tier chest reward (1 Apprentice .. 4 Rift Lord)
                             ulong Item = 0,    // Item: an item given on claim (the infinite Sabotage cards)
                             uint ItemCount = 0); // with Item: that many cards of a used-up consumable instead of owning an item

    private const eAchievementCategory G = eAchievementCategory.General, H = eAchievementCategory.Hero,
        S = eAchievementCategory.Stars, D = eAchievementCategory.Dashboard, I = eAchievementCategory.InGame,
        K = eAchievementCategory.Kills, U = eAchievementCategory.Unchained;

    // Title rewards (RDBVanity GUIDs in DataMap.xml).
    public const ulong TitleWarMage = 102534, TitleMaster = 102535, TitleRiftLord = 102536, TitleEngineer = 102533,
        TitleTinkerer = 102532, TitleEndless = 102531, TitleChaos = 102451;

    public static readonly Def[] Catalog =
    {
        new(1000, G, "ico_ach_complete_prologue", 1, Track.Prologue),
        new(1001, D, "ico_ach_unlock_warmage", 1, Track.TierUnlocked, Arg: 2),
        new(1002, D, "ico_ach_unlock_master", 1, Track.TierUnlocked, Arg: 3),
        new(1003, D, "ico_ach_unlock_riftlord", 1, Track.TierUnlocked, Arg: 4),
        new(1004, H, "ico_ach_bionka_damage", 200_000, Track.BestInMatch, "Damage", "Bionka"),
        new(1005, G, "ico_ach_weekly_challengeE", 1, Track.ChallengeWins),
        new(1006, S, "ico_ach_three_star_warmage", 0, Track.ThreeStarTier, Arg: 2, Title: TitleWarMage),
        new(1007, S, "ico_ach_three_star_master", 0, Track.ThreeStarTier, Arg: 3, Title: TitleMaster),
        new(1008, S, "ico_ach_three_star_riftlord", 0, Track.ThreeStarTier, Arg: 4, Title: TitleRiftLord),
        new(1009, D, "ico_ach_second_tier", 1, Track.TrapTier2),
        new(1010, D, "ico_ach_part_fivetraps", 5, Track.PartsInTraps),
        new(1011, I, "ico_ach_coin_collector", 150_000, Track.BestInMatch, "TotalCoin"),
        new(1012, K, "ico_ach_minions_in_air", 50, Track.Lifetime, "KillAir"),   // kills of enemies in the air (Physics falling); untested
        new(1013, I, "ico_ach_home_guardians", 100, Track.Lifetime, "GuardiansAtHome"),   // guardians placed at home (REventDataGuardianPlaced.IsAtHome)
        new(1014, D, "ico_ach_three_parts", 1, Track.ThreePartsInTrap, Title: TitleEngineer),
        new(1015, S, "ico_ach_five_star", 0, Track.FiveStarAll),
        new(1016, G, "ico_ach_starter_heroes_win", 3, Track.StarterHeroWins),
        new(1017, G, "ico_ach_party_leader", 5, Track.HeroLifetime, "PartyLeaderWin"),   // wins while leading a party of 2+ (server-side)
        new(1018, I, "ico_ach_rift_buster", 100, Track.HeroLifetime, "Task_SilverKillRifts"),   // rifts destroyed (the game's own counter)
        new(1019, U, "ico_ach_unchained_drops", 100, Track.Lifetime, "Pickup_RSpazPickup"),   // Unchained drops: RSpazPickup (the game calls the Unchained meter "spaz juice")
        new(1020, I, "ico_ach_place_traps", 10_000, Track.Lifetime, "TrapsBuilt"),
        new(1021, H, "ico_ach_maximilian_e", 20_000, Track.HeroLifetime, "Task_BronzeMaxDealDamageWithShield|Dmg_LightningShield_Warmage_m*", "Maximilian"),   // Can't Touch This damage to minions; untested
        new(1022, H, "ico_ach_ring_of_fireE", 75, Track.BestInMatch, "Task_BronzeSmolderBurnEnemies", "Smolder"),   // enemies burning at once (the game's own counter)
        new(1023, H, "ico_ach_bloodspike_meals", 500, Track.HeroLifetime, "Pickup_RPowerupBloodspikePassiveHeal", "Bloodspike"),   // Delicious Meals (47 in a test match)
        new(1024, H, "ico_ach_ivy_q", 250, Track.HeroLifetime, "Task_BronzeIvyKillSnaredEnemies|KillSt_Root", "Ivy"),   // Reach of Roots: kills of rooted enemies
        new(1025, H, "ico_ach_hogarth_secondary", 2_000, Track.BestInMatch, "Task_BronzeHogarthDealDamageWithCatch|PeakHit_Weapon_Hogarth_m1", "Hogarth"),   // the biggest single CATCH! hit (assumed his right click); untested
        new(1026, H, "ico_ach_dobbin_coinbag", 1_000, Track.HeroLifetime, "Pickup_RResourcePickupSpawn", "Dobbin"),   // coin bags: RResourcePickupSpawn (26 in a Dobbin test match)
        new(1027, H, "ico_ach_midnight_prowl", 30, Track.HeroLifetime, "Task_BronzeMidnightStayInvisible/60|StealthMinutes", "Midnight"),   // minutes in stealth (ESN_PawnStealthChanged pairs) as Midnight; untested
        new(1028, H, "ico_ach_stinkeye_orbs", 250, Track.HeroLifetime, "Pickup_RManaPickup", "Stinkeye"),   // mana orbs: RManaPickup; untested as Stinkeye
        new(1029, H, "ico_ach_zoey_secondary", 1_000, Track.HeroLifetime, "Task_BronzeZoeyKillWithBookClub|KillBy_RDamageVolume", "Zoey"),   // hazard kills as Zoey (her knockback is Book Club); a trap that throws it in (flip trap) is the last hitter instead and doesn't count
        new(1030, H, "ico_ach_oziel_souls", 500, Track.BestInMatch, "PeakGenericResource", "Oziel"),   // souls in 1 match: his soul resource (a generic resource), highest seen
        new(1031, K, "ico_ach_minion_100k", 100_000, Track.Lifetime, "MinionKills"),
        new(1032, K, "ico_ach_minion_hazards", 1_000, Track.Lifetime, "KillDmg_RDamageTypeDamageVolume"),   // any death by hazard damage, whatever pushed it in (a hero, a flip trap)
        new(1033, K, "ico_ach_enviromental_5k", 5_000, Track.Lifetime, "Task_SilverKillWithEnvironmentalTraps|KillBy_RTrapEnvironment*+KillBy_RThrownObject*"),   // environmental traps (the map's own: chandeliers, boulders, ...)
        new(1034, I, "ico_ach_coin_billionI", 200_000_000, Track.Lifetime, "TrapCoinSpent"),
        new(1035, U, "ico_ach_unchained_hour", 60, Track.Lifetime, "UnchainedMinutes"),   // minutes Unchained (the hook times ESN_PlayerUnchainedStart/End)
        new(1036, U, "ico_ach_five_star_natural", 1, Track.HeroLifetime, "FiveStarNoUnchained"),   // a five-star Master/Rift Lord win without going Unchained (server-side; own Unchained time)
        new(1037, H, "ico_ach_kill_minions_midair_while_pouncing", 1, Track.HeroLifetime, "Task_SilverBlackpawPounceKill|KillAir_Weapon_Blackpaw_m1", "Blackpaw"),   // a midair kill with Pounce (his right click); untested
        new(1038, D, "ico_ach_traps_tier7", 20, Track.TrapsTier7, Title: TitleTinkerer),
        new(1040, I, "ico_ach_combo_fifteen", 15, Track.BestInMatch, "BestCombo"),
        new(1041, K, "ico_ach_boss_kills", 500, Track.Lifetime, "NumBossKills"),
        new(1042, H, "ico_ach_tundra_shift", 250_000, Track.HeroLifetime, "Task_TundraRollDistance", "Tundra"),   // distance rolled (the game's own counter)
        new(1043, H, "ico_ach_gabriella_q", 30, Track.BestInMatch, "Task_SorceressKillWithKineticPulse|PeakKillBurst_Weapon_Sorceress_m1", "Gabriella"),   // most kills with one Kinetic Pulse: her right click (Steam: ACH_GABRIELLA_SECONDARY); untested
        new(1044, S, "ico_ach_weekly_challenge_50star", 50, Track.ChallengeStars),
        new(1045, I, "ico_ach_endless_wave_15", 15, Track.EndlessWaves),
        new(1046, I, "ico_ach_endless_wave_25", 25, Track.EndlessWaves),
        new(1047, I, "ico_ach_endless_wave_35", 35, Track.EndlessWaves),
        new(1048, I, "ico_ach_endless_wave_45", 45, Track.EndlessWaves, Title: TitleEndless),
        new(1049, H, "ico_ach_oziel_secondary", 1_000, Track.BestInMatch, "Task_OzielDealDamageWithSurge", "Oziel"),   // Surge damage (the game's own counter)
        new(1050, H, "ico_ach_oziel_passive", 2_000, Track.BestInMatch, "PeakGenericResource", "Oziel"),
        new(1051, H, "ico_ach_tundra_frozen_1000", 1_000, Track.HeroLifetime, "KillSt_Frozen", "Tundra"),   // kill tally: enemy frozen when it died
        new(1052, H, "ico_ach_tundra_e", 5_000, Track.HeroLifetime, "DisableSt_Frozen_with_None", "Tundra"),   // Flash Freeze: freezes by Tundra with no weapon hit behind them
        new(1053, H, "ico_ach_midnight_secondary", 100, Track.HeroLifetime, "Task_MidnightKillKoboldsWithRC|KillWith_Weapon_*_m1_on_*Kobold*", "Midnight"),   // Vital Strike = right click, on kobolds
        new(1054, H, "ico_ach_midnight_stunned_500", 500, Track.HeroLifetime, "Task_MidnightKillStunnedMinions|KillSt_Stun", "Midnight"),   // kill tally: enemy stunned when it died
        new(1055, H, "ico_ach_bionka_secondary", 5_000, Track.HeroLifetime, "KillWith_Weapon_*_m1", "Bionka"),   // Slam It Down = right click (tested)
        new(1056, H, "ico_ach_bionka_rifts_50", 50, Track.HeroLifetime, "Task_BionkaDestroyRifts", "Bionka"),   // rifts destroyed (the game's own counter)
        new(1057, H, "ico_ach_bionka_kobolds_1000", 1_000, Track.HeroLifetime, "Kill_*Kobold*", "Bionka"),
        new(1058, H, "ico_ach_stinkeye_secondary", 1_000, Track.HeroLifetime, "KillWith_Weapon_*_m1", "Stinkeye"),   // Arcane Anomaly = right click (both shots are Bomb_Stinkeye)
        new(1059, H, "ico_ach_dobbin_eA", 150, Track.BestInMatch, "KillByArch_Dynamite_ThrownObject_Dobbin", "Dobbin"),   // Spare Dynamite, in 1 match
        new(1060, H, "ico_ach_dobbin_earn_5m", 5_000_000, Track.HeroLifetime, "TotalCoin", "Dobbin"),
        new(1061, H, "ico_ach_hogarth_passive", 50, Track.BestInMatch, "PeakBuffStacks", "Hogarth"),   // ANGRY! at once (hook: highest stack count on a HUD buff)
        new(1062, H, "ico_ach_hogarth_damage_1m", 1_000_000, Track.BestInMatch, "DamageTaken", "Hogarth"),
        new(1063, H, "ico_ach_blackpaw_passive", 1_000, Track.HeroLifetime, "Task_BlackpawKillMarkedEnemies", "Blackpaw"),   // kills of wounded (marked) prey (the game's own counter)
        new(1064, H, "ico_ach_blackpaw_secondary", 1_000, Track.HeroLifetime, "Use_Weapon_Blackpaw_m1", "Blackpaw"),   // Pounce: his right click (38 uses in a test match)
        new(1065, H, "ico_ach_ivy_damage_minions_with_penetrating_shot", 500, Track.HeroLifetime, "Task_IvyPenetratingShotHazardKills|KillBy_RDamageVolume", "Ivy"),   // hazard kills as Ivy (her knockback is Penetrating Arrow); a trap that throws it in (flip trap) is the last hitter instead and doesn't count
        new(1066, H, "ico_ach_ivy_e", 1_000_000, Track.HeroLifetime, "HealingDone", "Ivy"),
        new(1067, H, "ico_ach_bloodspike_shiftE", 30, Track.BestInMatch, "TertiaryAbilityUseCount", "Bloodspike"),   // Homicidal Frenzy (Shift), in 1 game
        new(1068, H, "ico_ach_smolder_e", 50_000, Track.HeroLifetime, "Task_SmolderDealDamageWithIncinerate|Dmg_Incinerate_Smolder_m*", "Smolder"),   // Incinerate damage (ESN_MobDamaged's Damage); untested
        new(1069, H, "ico_ach_smolder_naptha", 1_000, Track.HeroLifetime, "Task_SmolderKillEnemiesWithNaptha|KillSt_Armor", "Smolder"),   // naphtha: an armor debuff (+fire damage taken)
        new(1070, H, "ico_ach_gabriella_e", 500, Track.HeroLifetime, "PrimaryAbilityUseCount", "Gabriella"),   // Blink (Q)
        new(1071, H, "ico_ach_mesmerize_minions_single_use", 50, Track.BestInMatch, "Task_SorceressMesmerize|PeakDisablesAfterUse_Mesmerize_Sorceress", "Gabriella"),   // most disables within 1s of Devious Allure; untested
        new(1072, H, "ico_ach_maximilian_secondary", 50, Track.BestInMatch, "Task_WarmageKillMinionsWithE|PeakKillBurst_ShotgunBlast_Warmage_m0", "Maximilian"),   // most In Your Faces kills within a second; untested
        new(1073, H, "ico_ach_maximilian_e", 10_000, Track.HeroLifetime, "DisableSt_Stun", "Maximilian"),   // stuns credited to the player as Maximilian
        new(1074, I, "ico_ach_damage_gear_50000", 50_000, Track.Lifetime, "Dmg_gear_*"),   // damage by gear items (gear_firebracers, ...)
        new(1075, G, "ico_ach_login_day_30", 30, Track.LoginDays),
        new(1076, I, "ico_ach_oil_gallons_1000I", 200, Track.HeroLifetime, "Task_DamageMinionsWithOil"),   // oil (the game's own counter; the game counts 5 gallons a unit)
        new(1077, K, "ico_ach_chandeliers_100", 100, Track.Lifetime, "Task_KillWithChandeliers|KillBy_*Chandelier*"),   // the game's counter or ours (chandeliers are thrown objects: RThrownObjectChandelier)
        new(1078, K, "ico_ach_boulders_100", 100, Track.Lifetime, "KillBy_*Boulder*"),   // Boulder Chute and Brimstone Boulder Chute (by source class); untested
        new(1079, K, "ico_ach_soldiers_10000", 10_000, Track.HeroLifetime, "Kill_RAIPawnSoldier*"),   // kill tally (match servers)
        new(1080, K, "ico_ach_orcs_10000", 10_000, Track.HeroLifetime, "Kill_RAIPawnOrc*"),
        new(1081, K, "ico_ach_ogres_5000", 5_000, Track.HeroLifetime, "Kill_RAIPawnOgre*"),
        new(1082, K, "ico_ach_archers_1000", 1_000, Track.HeroLifetime, "Kill_*Archer*+Kill_*Crossbowman*"),
        new(1083, K, "ico_ach_kobolds_10000", 10_000, Track.HeroLifetime, "Kill_*Kobold*"),
        new(1084, D, "ico_ach_open_chest_100", 100, Track.ChestsOpened),
        new(1085, S, "ico_ach_total_stars_200", 200, Track.TotalStars),
        new(1086, H, "ico_ach_Stinkeye_Place_Totems", 100, Track.HeroLifetime, "PrimaryAbilityUseCount+SecondaryAbilityUseCount", "Stinkeye"),   // both totems (Q, E)
        new(1087, H, "ico_ach_gabriella_secondary", 5_000, Track.HeroLifetime, "Task_SorceressFireTraps|TrapsForced", "Gabriella"),   // traps reset (ESN_TrapForceTriggered) as Gabriella; untested
        new(1088, H, "ico_ach_Bloodspike_Execute_Ogres", 50, Track.HeroLifetime, "Task_BloodspikeExecuteOgres", "Bloodspike"),   // ogres executed (the game's own counter)
        new(1089, H, "ico_ach_ivy_secondary", 5_000, Track.HeroLifetime, "Task_IvyDamageMinionsWithPenetratingShot|Hit_Weapon_Ivy_m1", "Ivy"),   // Penetrating Arrow hits (ESN_MobDamaged; 106 in a test match)
        new(1090, H, "ico_ach_Oziel_Damage_Self_With_Life_Tap", 25_000, Track.HeroLifetime, "Task_OzielDamageSelfWithLifeTap", "Oziel"),   // self-damage with Life Tap (the game's own counter)
        new(1091, H, "ico_ach_Zoey_Pet_Kills", 500, Track.HeroLifetime, "KillBy_RApprenticeFamiliar*", "Zoey"),   // Feebee's shots (RApprenticeFamiliarSeekingProjectile<School>)
        new(1092, H, "ico_ach_Dobbin_Dig_Mineshafts", 200, Track.HeroLifetime, "PrimaryAbilityUseCount", "Dobbin"),   // Mineshaft Shortcut (Q)
        new(1093, H, "ico_ach_Blackpaw_Summon_Gnolls", 100, Track.HeroLifetime, "PrimaryAbilityUseCount", "Blackpaw"),   // Call to the Beyond (Q), one per use
        new(1094, H, "ico_ach_Midnight_Dash_Distance", 26, Track.HeroLifetime, "Task_MidnightDashDistance/30769", "Midnight"),   // dash distance: the game's task completes at 800,000, shown as 26 miles
        new(1095, H, "ico_ach_Smolder_Kill_With_Passive", 500, Track.HeroLifetime, "Task_SmolderKillWithPassive|KillWith_None_by_Pawn_*", "Smolder"),   // From the Ashes: her own fire with no weapon or ability behind it
        new(1096, H, "ico_ach_Zoey_Change_Schools", 250, Track.HeroLifetime, "TertiaryAbilityUseCount", "Zoey"),   // Trial and Error (Shift) changes school
        new(1098, H, "ico_ach_Bloodspike_Bloodbath_Stacks", 50, Track.BestInMatch, "PeakBuffStacks", "Bloodspike"),   // Bloodbath (right click, decays): highest stack count on a HUD buff
        new(1099, H, "ico_ach_Zoey_Stun_Yourself", 15, Track.HeroLifetime, "Task_ZoeyStunYourself", "Zoey"),   // times stunned by her own fizzle (the game's own counter)
        new(1100, I, "ico_ach_Scroll_Resurrect_Teammates", 10, Track.HeroLifetime, "Task_ScrollResurrectTeammates"),   // teammates revived with a scroll (the game's own counter)
        new(1101, I, "ico_ach_Rift_Points_Saved", 50, Track.Lifetime, "RiftPointsSaved"),   // ESN_RiftPointSaved events; untested
        new(1102, H, "ico_ach_Temper_Kill_With_Hazards", 500, Track.HeroLifetime, "Task_TemperKillWithHazards|KillBy_RDamageVolume", "Temper"),   // hazard kills as Temper (his knockback is Bull Rush); a trap that throws it in (flip trap) is the last hitter instead and doesn't count
        new(1103, H, "ico_ach_Temper_Gain_Rage", 50, Track.HeroLifetime, "GenericResourceMaxed", "Temper"),   // max rage reached (hook: his rage bar, a generic resource, at its max)
        new(1125, I, "ico_ach_win_one_chaos_trial", 1, Track.ChaosWins),
        new(1126, I, "ico_ach_win_five_chaos_trialI", 5, Track.ChaosWins),
        new(1127, I, "ico_ach_win_fifteen_chaos_trial", 15, Track.ChaosWins),
        new(1128, I, "ico_ach_win_fifty_chaos_trial", 50, Track.ChaosWins, Title: TitleChaos),
        // Sabotage 101: reaching account level 5 unlocks the Sabotage tab (DashboardConfigs points at it).
        new(SabotageUnlockId, D, "ico_ach_Sabotage_Unlock", 1, Track.AccountLevel, Arg: 5),
        // Sabotage ranks (rank 5 is the bottom of a tier, rank 1 the top) and wins. The first wins give
        // tier chests; the other rewards (cards that are already yours, avatars) aren't given yet. The
        // card-use ones need counts the game doesn't report, so they stay at 0.
        new(1104, G, "ico_ach_Reach_Gold", 1, Track.SabotageRank, Arg: 10),
        new(1105, G, "ico_ach_Reach_Plat", 1, Track.SabotageRank, Arg: 15, Item: 101826, ItemCount: 10),       // "Infinite Forest Giants": not in the game data, 10 Forest Giants
        new(1106, G, "ico_ach_Reach_Diamond", 1, Track.SabotageRank, Arg: 20, Item: 101820, ItemCount: 10),    // "Infinite Lyzander": 10 Lyzander
        new(1111, G, "ico_ach_Reach_Gold_1", 1, Track.SabotageRank, Arg: 14, Item: 101800, ItemCount: 10),     // "Gnolls": 10 Gnoll Hunters
        new(1112, G, "ico_ach_Reach_Plat_1", 1, Track.SabotageRank, Arg: 19, Item: 100964, ItemCount: 10),     // "Infinite Rift Scroll": 10 Scrolls of the Empty Rift
        new(1113, G, "ico_ach_Reach_Diamond_1", 1, Track.SabotageRank, Arg: 24, Item: 101866, ItemCount: 10),  // "Infinite Gaeadin": 10 Gaeadin
        new(1122, G, "ico_ach_win_one_sabotage", 1, Track.SabotageWins, Chest: 1),
        new(1123, G, "ico_ach_win_two_sabotage", 2, Track.SabotageWins, Chest: 2),
        new(1124, G, "ico_ach_win_four_sabotage", 4, Track.SabotageWins, Chest: 2),
        new(1107, G, "ico_ach_win_five_sabotage", 5, Track.SabotageWins),
        new(1108, G, "ico_ach_win_ten_sabotage", 10, Track.SabotageWins),
        new(1109, G, "ico_ach_win_twentyfive_sabotage", 25, Track.SabotageWins),
        // The game's "Master Saboteur" title, for the "Master Saboteur" achievement.
        new(1110, G, "ico_ach_win_hundred_sabotage", 100, Track.SabotageWins, Title: 102530),
        new(1114, G, "ico_ach_use_unchained_scrollE", 150, Track.SabotageCardUse, Stat: "unchainedteam_unchainedscroll", Item: 102220),
        new(1115, G, "ico_ach_use_tubiforeE", 50, Track.SabotageCardUse, Stat: "tubifore_regular", Item: 102208),
        new(1116, G, "ico_ach_use_swifty", 75, Track.SabotageCardUse, Stat: "swiftyhooves_regular", Item: 102204),
        new(1117, G, "ico_ach_use_bomb", 50, Track.SabotageCardUse, Stat: "spell_thebomb_a2p_r", Item: 102216),
        new(1118, G, "ico_ach_use_unstable_rift", 35, Track.SabotageCardUse, Stat: "unstablerift_random", Item: 102217),
        new(1119, G, "ico_ach_use_kobold_pups", 25, Track.SabotageCardUse, Stat: "koboldpup_med", Item: 102212),
        new(1120, G, "ico_ach_use_hire_merc", 75, Track.SabotageCardUse, Stat: "spell_spawnrandommerc", Item: 102215),
        new(1129, G, "ico_ach_use_polymorph", 75, Track.SabotageCardUse, Stat: "spell_polychicken_t", Item: 102465),
        new(1130, H, "ico_ach_deadeye_bombA", 5_000, Track.HeroLifetime, "Task_DeadeyeDamageMinionsWithBomb|Hit_Weapon_Deadeye_m1", "Deadeye"),   // Bouncing Bomb hits (assumed his right click); untested
        new(1131, H, "ico_ach_deadeye_stacks", 1_000, Track.HeroLifetime, "Task_DeadeyeGainStacks", "Deadeye"),   // passive stacks gained (the game's own counter)
        new(1132, H, "ico_ach_deadeye_use_dashA", 500, Track.HeroLifetime, "Task_DeadeyeUseDash|Use_DodgeRoll_Deadeye", "Deadeye"),   // Outta the Way uses; untested
        new(1133, H, "ico_ach_master_use_rift", 100, Track.HeroLifetime, "Task_MasterSummonRifts|Use_Rift_Cygnus", "Cygnus"),   // Rift Shard uses; untested
        new(1134, H, "ico_ach_master_chain_lightning", 2_500, Track.HeroLifetime, "KillWith_Weapon_Cygnus_m1", "Cygnus"),   // Chain Lightning: his right click (kills by its jumps may show with no item and aren't counted)
        new(1135, H, "ico_ach_yilin_use_rc", 100, Track.HeroLifetime, "Use_Weapon_HookSword_m1", "Yi-Lin"),   // Imperial Reach: her right click (57 uses in a test match)
        new(1136, H, "ico_ach_yilin_e_hits", 2_500, Track.HeroLifetime, "Task_YiLinHitEnemiesWithE|Hit_SpinAttack_HookSword_m0", "Yi-Lin"),   // Tempest Strike hits; untested
        new(1137, H, "ico_ach_brass_rc_kills", 2_500, Track.HeroLifetime, "KillWith_Weapon_Brass_m1", "Brass"),   // Cannonball: her right click
        new(1138, H, "ico_ach_brass_pickup_scrap", 2_500, Track.HeroLifetime, "Pickup_RPickupScrap", "Brass"),   // scrap: RPickupScrap (37 in a Brass test match)
        new(1139, H, "ico_ach_brass_pickup_coinbags", 500, Track.HeroLifetime, "Task_BrassCoinBags|Pickup_RResourcePickupSpawn", "Brass"),   // Dobbin's coin bags, picked up as Brass; untested
    };

    public static IEnumerable<ulong> RewardTitles => Catalog.Where(d => d.Title != 0).Select(d => d.Title);
    // Items that only come from achievements (the infinite Sabotage cards): locked until claimed.
    public static readonly HashSet<ulong> RewardItems = Catalog.Where(d => d.Item != 0 && d.ItemCount == 0).Select(d => d.Item).ToHashSet();
    private static Def DefOf(ulong id) => Catalog.FirstOrDefault(d => d.Id == id);

    // ------------------------------------------------------------ definitions for the Dashboard

    private static ulong Target(Def d) => d.Track switch
    {
        Track.ThreeStarTier => (ulong)Math.Max(1, MapsOfTier(d.Arg).Count),
        Track.FiveStarAll => (ulong)Math.Max(1, SurvivalMaps().Count),
        _ => Math.Max(1, d.Target),
    };

    private static AchievementAward RewardOf(Def d) => new()
    {
        AchievementGUID = d.Id, GameStateID = Guid.Empty,
        Awards = d.Title != 0 || d.Item != 0 ? new List<BaseAwardEntry> { new ItemAward { AwardInventoryGUID = d.Title != 0 ? d.Title : d.Item, Quantity = Math.Max(1, d.ItemCount), HardAwardType = HardAwardTypes.ItemCredit } }
            : d.Chest != 0 ? new List<BaseAwardEntry> { new ChestAward { EventChestGUID = d.Chest, Quantity = 1, HardAwardType = HardAwardTypes.EventChest } }
            : new List<BaseAwardEntry>(),
    };

    public static bool HasChest(PlayerState.PendingChest c) => c.Kind == PlayerState.ChestKind.Achievement && c.Bucket != 0;
    // The opened chest of an achievement reward, for PlayerAwardNotification.
    // The chest screen waits for an AchievementAwardChestItem (RDBAchievementChestReward, a chest
    // reward); a plain AchievementAward is a non-chest reward and leaves the chest screen hanging.
    public static BaseAwardItem Opened(PlayerState.PendingChest c, List<BaseAwardEntry> contents) => HasChest(c)
        ? new AchievementAwardChestItem { AchievementGUID = c.AchievementId, EventChestGUID = c.Bucket, BucketID = c.Bucket, Awards = contents }
        : new AchievementAward { AchievementGUID = c.AchievementId, GameStateID = Guid.Empty, Awards = contents };


    // Steam API names (app 427270, from Steam's achievement schema), matched by title. The Dashboard
    // unlocks these on Steam for every completed achievement when config SteamAchievements is on.
    // Chest achievements (1104-1106, 1111-1113) were never Steam achievements.
    static readonly Dictionary<ulong, string> SteamNames = new()
    {
        [1000] = "ACH_COMPLETE_PROLOGUE",
        [1001] = "ACH_UNLOCK_WARMAGE",
        [1002] = "ACH_UNLOCK_MASTER",
        [1003] = "ACH_UNLOCK_RIFTLORD",
        [1004] = "ACH_BIONKA_DAMAGE",
        [1005] = "ACH_WEEKLY_CHALLENGE",
        [1006] = "ACH_THREE_STAR_WARMAGE",
        [1007] = "ACH_THREE_STAR_MASTER",
        [1008] = "ACH_THREE_STAR_RIFTLORD",
        [1009] = "ACH_SECOND_TIER",
        [1010] = "ACH_PART_FIVETRAPS",
        [1011] = "ACH_COIN_COLLECTOR",
        [1012] = "ACH_MINIONS_IN_AIR",
        [1013] = "ACH_HOME_GUARDIANS",
        [1014] = "ACH_THREE_PARTS",
        [1015] = "ACH_FIVE_STAR",
        [1016] = "ACH_STARTER_HEROES_WIN",
        [1017] = "ACH_PARTY_LEADER",
        [1018] = "ACH_RIFT_BUSTER",
        [1019] = "ACH_UNCHAINED_DROPS",
        [1020] = "ACH_PLACE_TRAPS",
        [1021] = "ACH_WARMAGE_Q",
        [1022] = "ACH_RING_OF_FIRE",
        [1023] = "ACH_BLOODSPIKE_MEALS",
        [1024] = "ACH_IVY_E",
        [1025] = "ACH_HOGARTH_SECONDARY",
        [1026] = "ACH_DOBBIN_COINBAG",
        [1027] = "ACH_MIDNIGHT_PROWL",
        [1028] = "ACH_STINKEYE_ORBS",
        [1029] = "ACH_ZOEY_SECONDARY",
        [1030] = "ACH_OZIEL_SOULS",
        [1031] = "ACH_MINION_100K",
        [1032] = "ACH_MINION_HAZARDS",
        [1033] = "ACH_ENVIRONMENTAL_5K",
        [1034] = "ACH_COIN_BILLION",
        [1035] = "ACH_USE_UNCHAINED_SCROLL",
        [1036] = "ACH_FIVE_STAR_NATURAL",
        [1037] = "ACH_BLACKPAW_PASSIVE",
        [1038] = "ACH_TRAPS_TIER7",
        [1040] = "ACH_COMBO_FIFTEEN",
        [1041] = "ACH_BOSS_KILLS",
        [1042] = "ACH_TUNDRA_SHIFT",
        [1043] = "ACH_GABRIELLA_SECONDARY",
        [1044] = "ACH_WEEKLY_CHALLENGE_50STAR",
        [1045] = "ACH_ENDLESS_WAVE_15",
        [1046] = "ACH_ENDLESS_WAVE_25",
        [1047] = "ACH_ENDLESS_WAVE_35",
        [1048] = "ACH_ENDLESS_WAVE_45",
        [1049] = "ACH_OZIEL_SECONDARY",
        [1050] = "ACH_OZIEL_PASSIVE",
        [1051] = "ACH_TUNDRA_FROZEN_1000",
        [1052] = "ACH_TUNDRA_E",
        [1053] = "ACH_MIDNIGHT_SECONDARY",
        [1054] = "ACH_MIDNIGHT_STUNNED_500",
        [1055] = "ACH_BIONKA_SECONDARY",
        [1056] = "ACH_BIONKA_RIFTS_50",
        [1057] = "ACH_BIONKA_KOBOLDS_1000",
        [1058] = "ACH_STINKEYE_SECONDARY",
        [1059] = "ACH_DOBBIN_E",
        [1060] = "ACH_DOBBIN_EARN_5M",
        [1061] = "ACH_HOGARTH_PASSIVE",
        [1062] = "ACH_HOGARTH_DAMAGE_1M",
        [1063] = "ACH_BLACKPAW_SECONDARY",
        [1064] = "ACH_BLACKPAW_INAIR",
        [1065] = "ACH_IVY_SECONDARY",
        [1066] = "ACH_IVY_Q",
        [1067] = "ACH_BLOODSPIKE_SHIFT",
        [1068] = "ACH_SMOLDER_E",
        [1069] = "ACH_SMOLDER_NAPTHA",
        [1070] = "ACH_GABRIELLA_Q",
        [1071] = "ACH_GABRIELLA_E",
        [1072] = "ACH_MAXIMILIAN_E",
        [1073] = "ACH_MAXIMILIAN_SECONDARY",
        [1074] = "ACH_DAMAGE_GEAR_50000",
        [1075] = "ACH_LOGIN_DAY_30",
        [1076] = "ACH_OIL_GALLONS_1000",
        [1077] = "ACH_CHANDELIERS_100",
        [1078] = "ACH_BOULDERS_100",
        [1079] = "ACH_SOLDIERS_10000",
        [1080] = "ACH_ORCS_10000",
        [1081] = "ACH_OGRES_5000",
        [1082] = "ACH_ARCHERS_1000",
        [1083] = "ACH_KOBOLDS_10000",
        [1084] = "ACH_OPEN_CHEST_100",
        [1085] = "ACH_TOTAL_STARS_200",
        [1086] = "ACH_STINKEYE_PLACE_TOTEMS",
        [1087] = "ACH_SORCERESS_FIRE_TRAPS",
        [1088] = "ACH_BLOODSPIKE_EXECUTE_OGRES",
        [1089] = "ACH_IVY_DAMAGE_MINIONS_WITH_PENETRATING_SHOT",
        [1090] = "ACH_OZIEL_DAMAGE_SELF_WITH_LIFE_TAP",
        [1091] = "ACH_ZOEY_PET_KILLS",
        [1092] = "ACH_DOBBIN_DIG_MINESHAFTS",
        [1093] = "ACH_BLACKPAW_SUMMON_GNOLLS",
        [1094] = "ACH_MIDNIGHT_DASH_DISTANCE",
        [1095] = "ACH_SMOLDER_KILL_WITH_PASSIVE",
        [1096] = "ACH_ZOEY_CHANGE_SCHOOLS",
        [1098] = "ACH_BLOODSPIKE_BLOODBATH_STACKS",
        [1099] = "ACH_ZOEY_STUN_YOURSELF",
        [1100] = "ACH_SCROLL_RESURRECT_TEAMMATES",
        [1101] = "ACH_RIFT_POINTS_SAVED",
        [1102] = "ACH_TEMPER_KILL_WITH_HAZARDS",
        [1103] = "ACH_TEMPER_USE_EXPLOSION",
        [1107] = "ACH_WIN_FIVE_SABOTAGE",
        [1108] = "ACH_WIN_TEN_SABOTAGE",
        [1109] = "ACH_WIN_TWENTYFIVE_SABOTAGE",
        [1110] = "ACH_WIN_HUNDRED_SABOTAGE",
        [1114] = "ACH_UNCHAINED_HOUR",
        [1115] = "ACH_USE_TUBIFORE",
        [1116] = "ACH_USE_SWIFTY",
        [1117] = "ACH_USE_BOMB",
        [1118] = "ACH_USE_UNSTABLE_RIFT",
        [1119] = "ACH_USE_KOBOLDS_PUPS",
        [1120] = "ACH_USE_HIRE_MERC",
        [1121] = "ACH_UNLOCK_SABOTAGE",
        [1122] = "ACH_WIN_ONE_SABOTAGE",
        [1123] = "ACH_WIN_TWO_SABOTAGE",
        [1124] = "ACH_WIN_FOUR_SABOTAGE",
        [1125] = "ACH_WIN_ONE_CHAOS_TRIAL",
        [1126] = "ACH_WIN_FIVE_CHAOS_TRIAL",
        [1127] = "ACH_WIN_FIFTEEN_CHAOS_TRIAL",
        [1128] = "ACH_WIN_FIFTY_CHAOS_TRIAL",
        [1129] = "ACH_USE_POLYMORPH",
        [1130] = "ACH_DEADEYE_BOMB",
        [1131] = "ACH_DEADEYE_STACKS",
        [1132] = "ACH_DEADEYE_USE_DASH",
        [1133] = "ACH_MASTER_USE_RIFT",
        [1134] = "ACH_MASTER_CHAIN_LIGHTNING_KILLS",
        [1135] = "ACH_YILIN_USE_RC",
        [1136] = "ACH_YILIN_E_HITS",
        [1137] = "ACH_BRASS_RC_KILLS",
        [1138] = "ACH_BRASS_PICKUP_SCRAP",
        [1139] = "ACH_BRASS_PICKUP_COINBAGS",
    };
    static string SteamName(ulong id) => ServerConfig.Current.SteamAchievements && SteamNames.TryGetValue(id, out var n) ? n : "";

    public static ResponseAchievementsProto Definitions() => new()
    {
        Achievements = Catalog.Select(d => new AchievementProtoForNetwork
        {
            AchievementGUID = d.Id, Category = d.Category, Categories = new List<eAchievementCategory> { d.Category },
            Icon = d.Icon, SteamAchievementID = SteamName(d.Id), PSNAchievementID = "",
            TaskProtos = new List<AchievementTaskProtoForNetwork> { new() { TaskGUID = TaskId, Denominator = Target(d) } },
            AwardItem = RewardOf(d),
        }).ToList(),
    };

    // ------------------------------------------------------------ progress

    private static List<ulong> SurvivalMaps() =>
        GameData.Buckets.SelectMany(b => b.GameMaps).Where(m => GameData.BucketOf(m) > 0).Distinct().ToList();

    private static List<ulong> MapsOfTier(uint tier) =>
        GameData.Buckets.Where(b => b.BucketID == tier).SelectMany(b => b.GameMaps).Where(m => GameData.BucketOf(m) == tier).Distinct().ToList();

    private static Dictionary<ulong, uint> BestStars(PlayerState p) =>
        p.MapResults.GroupBy(r => r.Map).ToDictionary(g => g.Key, g => g.Max(r => r.Stars));

    private static ulong HeroGuid(string name) =>
        Progression.Heroes.Values.FirstOrDefault(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase))?.Guid ?? 0;

    private static ulong Value(Def d, PlayerState p)
    {
        // A stat, "A+B" (a sum), "A*" (every stat matching), "A|B" (the larger: the game's own counter
        // or ours). Patterns didn't work here before: environment, chandelier and boulder kills read 0.
        double Part(string k) => k.Contains('*')
            ? p.LifetimeStats.Where(kv => Glob(k).IsMatch(kv.Key)).Sum(kv => kv.Value)
            : p.LifetimeStats.GetValueOrDefault(k);
        double Stat(string k) => k.Split('|').Max(alt => alt.Split('+').Sum(Part));
        switch (d.Track)
        {
            case Track.Prologue: return 1;   // the Prologue always counts as done here
            case Track.TierUnlocked: return Progression.HighestTier() >= d.Arg ? 1u : 0u;
            case Track.ThreeStarTier: { var best = BestStars(p); return (ulong)MapsOfTier(d.Arg).Count(m => best.GetValueOrDefault(m) >= 3); }
            case Track.FiveStarAll: { var best = BestStars(p); return (ulong)SurvivalMaps().Count(m => best.GetValueOrDefault(m) >= 5); }
            case Track.TotalStars: return (ulong)BestStars(p).Values.Sum(s => (long)s);
            case Track.TrapTier2: return p.Owned.Any(o => GameData.TrapGear.Contains(o.Key) && o.Value.Strength >= 1) ? 1u : 0u;
            case Track.TrapsTier7: return (ulong)p.Owned.Count(o => GameData.TrapGear.Contains(o.Key) && o.Value.Strength >= GameData.MaxTrapStrength);
            case Track.PartsInTraps: return (ulong)p.TrapParts.Count(t => t.Value.Skip(1).Any(x => x != 0));
            case Track.ThreePartsInTrap: return p.TrapParts.Any(t => t.Value.Skip(1).Count(x => x != 0) >= 3) ? 1u : 0u;
            case Track.StarterHeroWins:
                return (ulong)ServerConfig.Current.Progression.StarterHeroes.Count(n =>
                    p.Heroes.TryGetValue(HeroGuid(n), out var t) && t.Wins > 0);
            case Track.LoginDays: return p.LoginDaysTotal;
            case Track.EndlessWaves: return p.MapResults.Select(r => (ulong)r.BestWaves).DefaultIfEmpty(0ul).Max();
            case Track.ChallengeWins: return (ulong)p.MapResults.Count(r => r.Won && Challenges.IsChallengeMap(r.Map));
            case Track.ChallengeStars:
                return (ulong)p.MapResults.Where(r => Challenges.IsChallengeMap(r.Map)).GroupBy(r => r.Map).Sum(g => (long)g.Max(r => r.Stars));
            case Track.ChestsOpened: return p.ChestsOpened;
            case Track.ChaosWins: return p.ChaosTrialsWon;
            case Track.AccountLevel: return p.Level >= d.Arg ? 1u : 0u;
            case Track.SabotageWins: return p.SabotageWins;
            case Track.SabotageCardUse: return p.SabotageCardUses.GetValueOrDefault(d.Stat ?? "");
            case Track.SabotageRank: return p.SabotageMmr >= 0 && Sabotage.RankIndex(p.SabotageMmr) >= d.Arg ? 1u : 0u;
            case Track.Lifetime: return (ulong)Math.Max(0, Stat(d.Stat));
            case Track.BestInMatch:
            case Track.HeroLifetime: return (ulong)Math.Max(0, p.AchievementProgress.GetValueOrDefault(d.Id));
            default: return 0;
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Text.RegularExpressions.Regex> Globs = new();
    private static System.Text.RegularExpressions.Regex Glob(string pattern) => Globs.GetOrAdd(pattern, p =>
        new System.Text.RegularExpressions.Regex("^" + System.Text.RegularExpressions.Regex.Escape(p).Replace("\\*", ".*") + "$"));

    // Per-match achievements: the best single-match values and hero lifetime totals.
    public static void RecordMatch(ulong hero, MatchStats st)
    {
        if (st == null || st.Count == 0) return;
        string heroName = Progression.Heroes.TryGetValue(hero, out var h) ? h.Name : "";
        // A stat, a sum "A+B", or a pattern with * over the stats (kill tallies: Kill_*Kobold*).
        double One(string k) => k.Contains('*')
            ? st.Values.Where(kv => Glob(k).IsMatch(kv.Key)).Sum(kv => kv.Value)
            : st.Get(k);
        // "Task_X|old": the game's own counter when this match has them (FeatTasks), else the old
        // stat. "X/n": X divided by n (units the Dashboard shows differently).
        bool hasTasks = st.Values.Keys.Any(x => x.StartsWith("Task_", StringComparison.Ordinal));
        double Scaled(string k)
        {
            int slash = k.IndexOf('/');
            return slash > 0 && double.TryParse(k[(slash + 1)..], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double n) && n > 0
                ? One(k[..slash]) / n : One(k);
        }
        double Get(string k)
        {
            if (k == "Damage") return st.Get("MobDamageDealt") + st.Get("PlayerDamageDealt");
            int bar = k.IndexOf('|');
            /* the game's counter only when it sent that one (Hogarth's CATCH! counter never came, so
               the biggest-hit stat beside it was never used) */
            if (bar > 0) k = hasTasks && k[..bar].Split('/')[0].Split('+').All(x => x.Contains('*') || st.Has(x)) ? k[..bar] : k[(bar + 1)..];
            return k.Split('+').Sum(Scaled);
        }
        PlayerState.Mutate(p =>
        {
            foreach (Def d in Catalog.Where(d => d.Track is Track.BestInMatch or Track.HeroLifetime))
            {
                if (d.Hero != null && !string.Equals(d.Hero, heroName, StringComparison.OrdinalIgnoreCase)) continue;
                double v = Get(d.Stat), cur = p.AchievementProgress.GetValueOrDefault(d.Id);
                p.AchievementProgress[d.Id] = d.Track == Track.BestInMatch ? Math.Max(cur, v) : cur + v;
            }
        });
    }

    private static AchievementForNetwork ToNetwork(Def d, PlayerState p)
    {
        ulong target = Target(d), v = Math.Min(Value(d, p), target);
        bool done = p.AchievementsDone.Contains(d.Id) || v >= target;
        if (done) v = target;
        return new AchievementForNetwork
        {
            AchievementGUID = d.Id, Completed = done,
            AchievementTasksForNetwork = new List<AchievementTaskForNetwork>
            {
                new() { TaskGUID = TaskId, Completed = done, Numerator = v, Denominator = target },
            },
        };
    }

    // Marks newly completed achievements (their rewards go to the inbox) and returns them.
    private static List<Def> Update()
    {
        var newly = new List<Def>();
        PlayerState.Mutate(p =>
        {
            foreach (Def d in Catalog)
            {
                if (p.AchievementsDone.Contains(d.Id) || d.Track == Track.None || Value(d, p) < Target(d)) continue;
                p.AchievementsDone.Add(d.Id);
                newly.Add(d);
                if (d.Title != 0 || d.Chest != 0 || d.Item != 0)
                    p.PendingChests.Add(new PlayerState.PendingChest
                    {
                        Id = ++p.LastMessageId, Kind = PlayerState.ChestKind.Achievement, AchievementId = d.Id, Bucket = d.Chest, Created = DateTime.UtcNow,
                    });
            }
        });
        foreach (Def d in newly)
            Log.Info($"Achievement complete: {d.Id}{(d.Title != 0 ? " (title reward waiting in the inbox)" : d.Chest != 0 ? " (chest reward waiting in the inbox)" : d.Item != 0 ? " (card reward waiting in the inbox)" : "")}");
        return newly;
    }

    // Everything for the Dashboard at login: the definitions, then the player's progress.
    public static IEnumerable<BotNetMessage> LoginPackets(Session s)
    {
        Update();
        yield return Reply.Push(s, Definitions());
        yield return Reply.Push(s, ProgressPush());
    }

    public static PushPlayerAchievements ProgressPush()
    {
        var p = PlayerState.Current;
        return new PushPlayerAchievements { Achievements = Catalog.Select(d => ToNetwork(d, p)).ToList() };
    }

    // After anything that can move an achievement: the progress (the Dashboard shows the popups
    // itself) and the inbox messages of rewards just earned.
    public static IEnumerable<BotNetMessage> Pushes(Session s)
    {
        var newly = Update();
        var list = new List<BotNetMessage> { Reply.Push(s, ProgressPush()) };
        var ids = newly.Select(d => d.Id).ToHashSet();
        var msgs = PlayerState.Current.PendingChests.Where(c => c.Kind == PlayerState.ChestKind.Achievement && ids.Contains(c.AchievementId)).ToList();
        if (msgs.Count > 0) list.Add(Reply.Push(s, Handlers.MessagesPush(msgs)));
        return list;
    }

    // ------------------------------------------------------------ rewards

    public static NetworkPlayerMessage ToMessage(PlayerState.PendingChest c)
    {
        Def d = DefOf(c.AchievementId);
        return new NetworkAchievementAwardMessage
        {
            PlayerMessageID = c.Id, AchievementGUID = c.AchievementId,
            Items = new List<BaseAwardItem> { d != null ? RewardOf(d) : new AchievementAward { AchievementGUID = c.AchievementId, Awards = new() } },
        };
    }

    // Claiming the inbox message: the title becomes owned.
    public static void Claim(PlayerState.PendingChest c)
    {
        Def d = DefOf(c.AchievementId);
        PlayerState.Mutate(p =>
        {
            if (d?.Title is ulong t and not 0 && !p.Owned.ContainsKey(t)) p.Owned[t] = new PlayerState.OwnedItem { Count = 1, New = true };
            if (d?.Item is ulong it and not 0)
            {
                if (d.ItemCount > 0) p.Consumables[it] = p.Consumables.GetValueOrDefault(it) + d.ItemCount;
                else if (!p.Owned.ContainsKey(it)) p.Owned[it] = new PlayerState.OwnedItem { Count = 1, New = true };
            }
            p.PendingChests.RemoveAll(x => x.Id == c.Id);
        });
        Log.Info($"Achievement {c.AchievementId} reward claimed" + (d?.Title is ulong tt and not 0 ? $": title {tt}" : d?.Item is ulong ii and not 0 ? $": item {ii}" : ""));
    }
}
