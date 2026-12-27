using System;
using System.Linq;
using Ruri.Core.Progression;

namespace Ruri.Quests.Offers;

/// <summary>Whether a quest can be accepted now: the first reason found, plain Chinese.</summary>
public static class QuestOfferRules
{
    private const ushort DomanEnclaveStory = 3153;
    private const int DomanEnclaveNeeded = 75;
    private const ushort ChocoboRacingStory = 576;
    private const int ChocoboRankNeeded = 40;
    private const ushort SailorsLimsaGridania = 674;
    private const ushort SailorsUldah = 673;
    private const byte Uldah = 3;
    private const byte FreeTrialExpansion = 3;
    private const int FreeTrialLevel = 80;

    /// <param name="offer">Already completed by <see cref="QuestOfferBook.Complete"/>.</param>
    public static string? WhyNot(QuestOffer offer, IQuestOfferState state, QuestOfferBook book)
    {
        ArgumentNullException.ThrowIfNull(offer);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(book);
        return Taken(offer, state) ?? Unobtainable(offer, state, book) ?? Locked(offer, state, book);
    }

    private static string? Taken(QuestOffer offer, IQuestOfferState state)
    {
        if (state.IsAccepted(offer.Id))
            return "已经接了";
        if (offer is { Repeatable: true, Tribe: not 0 })
        {
            if (state.IsDailyCompleted(offer.Id))
                return "今天已经做过";
            return state.IsDailyOffered(offer) ? null : "今天友好部族没有给出这个任务";
        }

        if (offer is { Repeatable: true, RepeatFlag: not 0 })
            return state.IsRepeatFlagSet(offer.RepeatFlag) ? "这一期已经做过，等刷新" : null;
        return state.IsCompleted(offer.Id) ? "已经完成" : null;
    }

    private static string? Unobtainable(QuestOffer offer, IQuestOfferState state, QuestOfferBook book)
    {
        if (book.Removed.Contains(offer.Id))
            return "这个任务已经从游戏里移除";
        if (offer.Expansion > state.MaxExpansion)
            return "没有开通这个资料片";
        if (book.Retainer.Contains(offer.Id) && state.MaxLevel == FreeTrialLevel && state.MaxExpansion == FreeTrialExpansion)
            return "免费试玩不能接雇员任务";
        return Excluded(offer, state, book) ?? WrongStart(offer, state, book);
    }

    private static string? Excluded(QuestOffer offer, IQuestOfferState state, QuestOfferBook book)
    {
        var done = offer.Locks.Where(state.IsCompleted).ToArray();
        var locked = offer.LocksJoin switch
        {
            QuestJoin.All => done.Length > 0 && done.Length == offer.Locks.Count,
            QuestJoin.AtLeastOne => done.Length > 0,
            _ => false,
        };
        var by = locked
            ? done[0]
            : book.Exclusive.Where(group => group.Contains(offer.Id))
                .SelectMany(static group => group)
                .Select(static id => (ushort)id)
                .FirstOrDefault(id => id != offer.Id && state.IsCompleted(id));
        return by == 0 ? null : $"已经做了互斥的任务「{state.QuestName(by)}」";
    }

    private static string? WrongStart(QuestOffer offer, IQuestOfferState state, QuestOfferBook book)
    {
        // Without a known start nothing is ruled out.
        if (state.FirstClass != 0
            && book.StartClassLocks.Any(entry => (entry.Key == state.FirstClass ? entry.Value.AsStart : entry.Value.Otherwise).Contains(offer.Id)))
            return "这个任务只给别的起始职业";
        if (state.FirstClass != 0 && book.CloseToHome.TryGetValue(offer.Id, out var needed) && needed != state.FirstClass
            && book.CloseToHome.Keys.Any(id => state.IsAccepted((ushort)id) || state.IsCompleted((ushort)id)))
            return "这个任务只给别的起始职业";
        var wrongTown = state.StartTown != 0
            && ((offer.StartTown != 0 && offer.StartTown != state.StartTown)
                || (offer.Id == SailorsLimsaGridania && state.StartTown == Uldah)
                || (offer.Id == SailorsUldah && state.StartTown != Uldah));
        return wrongTown ? "这个任务只给别的起始城市" : null;
    }

    private static string? Locked(QuestOffer offer, IQuestOfferState state, QuestOfferBook book)
    {
        if (offer.Level > state.BestLevel(offer.Classes))
        {
            return offer.Classes.Count == 0
                ? $"等级不够，要 {offer.Level} 级"
                : $"等级不够，要{state.ClassNames(offer.Classes)} {offer.Level} 级";
        }

        if (offer.GrandCompany != 0 && offer.GrandCompany != state.GrandCompany)
            return "要加入别的大国防联军";
        if (offer.GrandCompany != 0 && offer.GrandCompanyRank > state.GrandCompanyRank)
            return "大国防联军军衔不够";
        if (offer is { Tribe: not 0, Repeatable: false })
        {
            var standing = state.Tribe(offer.Tribe);
            var enough = standing.Rank > offer.TribeRank || (standing.Rank == offer.TribeRank && standing.Reputation >= standing.Needed);
            if (!enough)
                return "友好部族的友好度不够";
        }

        if (book.Delivery.Contains(offer.Id) && offer.DeliveryLevel > state.DeliveryLevel)
            return $"送信等级不够，要 {offer.DeliveryLevel} 级";
        if (book.Retainer.Contains(offer.Id) && !state.HasRetainers)
            return "还没有雇员";
        return MissingPrevious(offer, state) ?? MissingDuty(offer, state) ?? Special(offer, state, book);
    }

    private static string? MissingPrevious(QuestOffer offer, IQuestOfferState state)
    {
        var missing = offer.Previous.Where(previous => !IsMet(previous, state)).ToArray();
        if (missing.Length == 0 || (offer.PreviousJoin == QuestJoin.AtLeastOne && missing.Length < offer.Previous.Count))
            return null;
        var names = string.Join("、", missing.Take(3).Select(previous => $"「{state.QuestName(previous.Quest)}」"));
        return offer.PreviousJoin == QuestJoin.AtLeastOne
            ? $"要先完成前置任务之一：{names}"
            : $"要先完成前置任务{names}{(missing.Length > 3 ? $"等 {missing.Length} 个" : string.Empty)}";
    }

    private static bool IsMet(QuestPrerequisite previous, IQuestOfferState state)
        => state.IsCompleted(previous.Quest)
           || (previous.Sequence != 0 && state.IsAccepted(previous.Quest) && state.Sequence(previous.Quest) >= previous.Sequence);

    private static string? MissingDuty(QuestOffer offer, IQuestOfferState state)
    {
        var done = offer.Duties.Count(state.IsDutyCompleted);
        var met = done == offer.Duties.Count || (offer.DutiesJoin == QuestJoin.AtLeastOne && done > 0);
        return met ? null : "要先通关前置副本";
    }

    private static string? Special(QuestOffer offer, IQuestOfferState state, QuestOfferBook book)
    {
        if ((offer.Mount != 0 && !state.IsMountUnlocked(offer.Mount))
            || (book.Mounts.TryGetValue(offer.Id, out var mounts) && !mounts.All(state.IsMountUnlocked)))
            return "还没有需要的坐骑";
        if (offer.Id == ChocoboRacingStory && state.ChocoboRank < ChocoboRankNeeded)
            return $"竞赛陆行鸟要 {ChocoboRankNeeded} 级";
        if (book.UnlockLinks.TryGetValue(offer.Id, out var link) && !state.IsUnlockLinkUnlocked(link))
            return "前置内容还没解锁";
        if (MissingAchievement(offer, state, book) is { } achievement)
            return achievement;
        if (offer.SatisfactionNpc != 0 && state.SatisfactionRank(offer.SatisfactionNpc) < offer.SatisfactionLevel)
            return $"老主顾满意度不够，要 {offer.SatisfactionLevel} 级";
        if (state.OpenCrystariumQuests is { } open && CrystariumDeliveries.WhyNotOffered(offer.Id, open) is { } crystarium)
            return crystarium;
        if (offer.Id == DomanEnclaveStory)
        {
            if (state.DomanEnclaveMilestone is not { } milestone)
                return "多玛飞地的重建进度还没有加载，先去一次多玛飞地";
            if (milestone < DomanEnclaveNeeded)
                return "多玛飞地的重建进度不够";
        }

        if (offer.Festival != 0 && !state.IsFestivalActive(offer.Festival))
            return "现在没有这个季节活动";
        return IsOfferedAt(offer, state.EorzeaTime)
            ? null
            : $"只能在艾欧泽亚时间 {offer.BellStart / 100}:{offer.BellStart % 100:00} 到 {offer.BellEnd / 100}:{offer.BellEnd % 100:00} 接";
    }

    private static string? MissingAchievement(QuestOffer offer, IQuestOfferState state, QuestOfferBook book)
    {
        if (!book.Achievements.TryGetValue(offer.Id, out var achievements))
            return null;
        var states = achievements.Select(id => state.IsAchievementComplete((int)id)).ToArray();
        if (states.Contains(false))
            return "需要的成就还没完成";
        return states.Contains(null) ? "成就还没有加载，打开一次成就窗口再试" : null;
    }

    private static bool IsOfferedAt(QuestOffer offer, int time)
    {
        if (offer is { BellStart: 0, BellEnd: 0 })
            return true;
        return offer.BellStart <= offer.BellEnd
            ? time >= offer.BellStart && time < offer.BellEnd
            : time >= offer.BellStart || time < offer.BellEnd;
    }
}
