using CsCheck;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Posting;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Tests.Posting;

/// <summary>
/// The completeness check of D-71 as a pure function (step 5 brief, item 3): the posting event catalogue and the counted
/// roles (P5-3, P5-17, D-67), the horizon (P5-5), gap reporting (RR-144), the enumerated combinations, and a seeded
/// property test that ties the gaps to the resolver itself.
/// </summary>
[Trait("Category", "Unit")]
public sealed class PostingProfileGapsTests
{
    private static readonly Guid CompanyId = Guid.Parse("00000000-0000-7000-8000-00000000c001");
    private static readonly Code CompanyCode = Code.From("SE01");
    private static readonly Code TradeGoods = Code.From("TRADE_GOODS");
    private static readonly Code Freight = Code.From("FREIGHT");
    private static readonly Guid ActiveAccount = Guid.Parse("00000000-0000-7000-8000-00000000a001");
    private static readonly Guid BlockedAccount = Guid.Parse("00000000-0000-7000-8000-00000000a002");

    /// <summary>The codes of the Specification's DocumentType table (Phases 0 to 2).</summary>
    private static readonly string[] SpecificationDocumentTypes =
    [
        "MANUAL_JOURNAL", "INVENTORY_ADJUSTMENT", "STOCK_STATUS_CHANGE", "SALES_ORDER", "DELIVERY", "CUSTOMER_INVOICE",
        "CREDIT_NOTE", "CUSTOMER_PAYMENT", "CUSTOMER_RETURN", "VAT_SETTLEMENT", "OPENING_OPEN_ITEMS", "GOODS_RECEIPT",
    ];

    private static BusinessDate D(string iso) => BusinessDate.Parse(iso);

    private static HorizonPeriod Period(string start, string end, bool closed = false) => new(D(start), D(end), closed);

    private static PostingRuleCandidate Rule(string role, PostingKeys keys, MasterDataStatus status = MasterDataStatus.Active, string from = "2026-01-01", string? to = null) =>
        new(Guid.NewGuid(), role, keys, status == MasterDataStatus.Active ? ActiveAccount : BlockedAccount, status, D(from), to is null ? null : D(to));

    private static CheckedCombination Inventory(Code group) => new(AccountRoles.Inventory, new PostingKeys(group));

    private static IReadOnlyList<PostingProfileGap> Find(IReadOnlyList<HorizonPeriod> periods, IReadOnlyList<CheckedCombination> combinations, IReadOnlyList<PostingRuleCandidate> rules) =>
        PostingProfileGaps.Find(CompanyId, CompanyCode, periods, combinations, rules);

    private static PostingProfileGap Gap(CheckedCombination combination, string from, string? to) =>
        new(CompanyId, CompanyCode, combination.AccountRole, combination.Keys, D(from), to is null ? null : D(to));

    /// <summary>Twelve monthly periods of a calendar year, the first <paramref name="closedMonths"/> of them Closed.</summary>
    private static List<HorizonPeriod> CalendarYear(int year, int closedMonths = 0) =>
        [.. Enumerable.Range(1, 12).Select(month =>
        {
            DateOnly start = new(year, month, 1);
            return new HorizonPeriod(new BusinessDate(start), new BusinessDate(start.AddMonths(1).AddDays(-1)), month <= closedMonths);
        })];

    // 1. The catalogue and the counted roles (P5-3, D-67).

    [Fact]
    public void P5_3_D_67_D_32_every_registered_document_type_that_posts_to_the_general_ledger_is_built_and_has_a_posting_event()
    {
        // Review of pull request 85: the built set is the registry's general-ledger-posting types, and each has at least one
        // catalogue event, so a step that registers a posting type without its events fails here instead of leaving its roles uncounted.
        string[] posting = [.. DocumentTypes.All.Where(type => type.PostsGeneralLedger).Select(type => type.Code).Order(StringComparer.Ordinal)];
        Assert.Equal(posting, PostingEvents.BuiltDocumentTypes.Order(StringComparer.Ordinal));
        Assert.All(posting, code => Assert.Contains(PostingEvents.All, posting => string.Equals(posting.DocumentType, code, StringComparison.Ordinal)));
    }

    [Fact]
    public void P5_3_D_67_counted_roles_are_the_roles_of_the_events_whose_document_types_are_built()
    {
        string[] expectedFromBuilt = [.. PostingEvents.All
            .Where(posting => posting.DocumentType is { } type && PostingEvents.BuiltDocumentTypes.Contains(type))
            .SelectMany(posting => posting.Roles)
            .Distinct(StringComparer.Ordinal)];

        Assert.Equal(expectedFromBuilt, PostingEvents.CountedRoles);
        Assert.Equal(["INVENTORY_ADJUSTMENT", "MANUAL_JOURNAL"], PostingEvents.BuiltDocumentTypes.Order(StringComparer.Ordinal));
        Assert.Equal(new HashSet<string>(StringComparer.Ordinal) { AccountRoles.Inventory, AccountRoles.InventoryAdjustment }, PostingEvents.CountedRoles.ToHashSet(StringComparer.Ordinal));
        Assert.Equal(PostingEvents.CountedRoles.Count, PostingEvents.CountedRoles.Distinct(StringComparer.Ordinal).Count());
        // E-09 has no roles, so the manual journal adds none to the counted ones (D-75).
        Assert.Equal(["E-01", "E-02", "E-09"], PostingEvents.Built.Select(posting => posting.Id));
        Assert.True(PostingEvents.IsCounted(AccountRoles.Inventory));
        Assert.True(PostingEvents.IsCounted(AccountRoles.InventoryAdjustment));
    }

    [Fact]
    public void D_91_D_71_E_14_names_GOODS_RECEIPT_which_is_not_built_so_its_accrual_role_and_the_reversal_difference_are_not_counted()
    {
        PostingEventDefinition receipt = Assert.Single(PostingEvents.All, posting => posting.Id == "E-14");

        Assert.Equal("GOODS_RECEIPT", receipt.DocumentType);
        Assert.Equal([AccountRoles.Inventory, AccountRoles.GoodsReceivedNotInvoiced], receipt.Roles);
        Assert.DoesNotContain("GOODS_RECEIPT", PostingEvents.BuiltDocumentTypes);
        Assert.DoesNotContain(receipt, PostingEvents.Built);
        foreach (string role in new[] { AccountRoles.GoodsReceivedNotInvoiced, AccountRoles.ReceiptReversalDifference })
        {
            Assert.False(PostingEvents.IsCounted(role));
            Assert.All(Enum.GetValues<ItemType>(), type => Assert.DoesNotContain(role, PostingEvents.CountedRolesFor(type)));
        }
    }

    [Fact]
    public void P5_3_D_65_ROUNDING_of_E_10_is_not_counted_in_Phase_0()
    {
        PostingEventDefinition rounding = Assert.Single(PostingEvents.All, posting => posting.Id == "E-10");

        Assert.Contains(AccountRoles.Rounding, rounding.Roles);
        Assert.False(PostingEvents.IsCounted(AccountRoles.Rounding));
        Assert.DoesNotContain(AccountRoles.Rounding, PostingEvents.CountedRoles);
    }

    [Fact]
    public void P5_3_D_71_D_91_the_catalogue_holds_E_01_to_E_14_in_order_with_Specification_document_types_and_known_roles()
    {
        Assert.Equal(Enumerable.Range(1, 14).Select(n => $"E-{n:00}"), PostingEvents.All.Select(posting => posting.Id));
        foreach (PostingEventDefinition posting in PostingEvents.All)
        {
            Assert.True(posting.DocumentType is null || SpecificationDocumentTypes.Contains(posting.DocumentType, StringComparer.Ordinal), $"{posting.Id}: {posting.DocumentType}");
            Assert.All(posting.Roles, role => Assert.True(AccountRoles.Contains(role), $"{posting.Id}: {role}"));
        }

        foreach (string type in PostingEvents.BuiltDocumentTypes)
        {
            Assert.Contains(type, SpecificationDocumentTypes);
        }
    }

    // 2. Counted roles per item type (P5-17).

    [Fact]
    public void P5_17_Stocked_items_count_INVENTORY_and_INVENTORY_ADJUSTMENT_NonStocked_and_Service_count_none()
    {
        Assert.Equal(
            new HashSet<string>(StringComparer.Ordinal) { AccountRoles.Inventory, AccountRoles.InventoryAdjustment },
            PostingEvents.CountedRolesFor(ItemType.Stocked).ToHashSet(StringComparer.Ordinal));
        Assert.Empty(PostingEvents.CountedRolesFor(ItemType.NonStocked));
        Assert.Empty(PostingEvents.CountedRolesFor(ItemType.Service));
    }

    [Fact]
    public void P5_17_ForGroups_checks_only_groups_used_by_Stocked_items_with_every_reason_code()
    {
        IReadOnlyList<CheckedCombination> combinations = PostingProfileGaps.ForGroups(
        [
            new ActiveGroup(TradeGoods, new HashSet<ItemType> { ItemType.Stocked, ItemType.Service }),
            new ActiveGroup(Freight, new HashSet<ItemType> { ItemType.NonStocked, ItemType.Service }),
        ]);

        Assert.Equal(5, combinations.Count);
        Assert.All(combinations, combination => Assert.Equal(TradeGoods, combination.Keys.ItemPostingGroup));
        Assert.Single(combinations, combination => combination.AccountRole == AccountRoles.Inventory);
        Assert.Equal(
            Enum.GetValues<ReasonCode>().ToHashSet(),
            combinations.Where(combination => combination.AccountRole == AccountRoles.InventoryAdjustment).Select(combination => combination.Keys.ReasonCode!.Value).ToHashSet());
    }

    // 3. The horizon (P5-5).

    [Fact]
    public void P5_5_horizon_starts_at_the_earliest_period_that_is_not_Closed()
    {
        List<HorizonPeriod> periods = [Period("2026-03-01", "2026-03-31"), Period("2026-01-01", "2026-01-31", closed: true), Period("2026-02-01", "2026-02-28"), Period("2026-04-01", "2026-04-30", closed: true)];

        Assert.Equal(D("2026-02-01"), PostingProfileGaps.HorizonStart(periods));
        Assert.Equal(D("2026-02-01"), PostingProfileGaps.HorizonStart(CalendarYear(2026, closedMonths: 1)));
    }

    [Fact]
    public void P5_5_horizon_is_empty_with_no_periods_or_all_Closed_and_Find_reports_no_gap()
    {
        List<HorizonPeriod> allClosed = CalendarYear(2026, closedMonths: 12);

        Assert.Null(PostingProfileGaps.HorizonStart([]));
        Assert.Null(PostingProfileGaps.HorizonStart(allClosed));
        Assert.Empty(Find([], [Inventory(TradeGoods)], []));
        Assert.Empty(Find(allClosed, [Inventory(TradeGoods)], []));
    }

    [Fact]
    public void P5_5_dates_before_the_horizon_need_no_rule()
    {
        CheckedCombination combination = Inventory(TradeGoods);

        IReadOnlyList<PostingProfileGap> gaps = Find(CalendarYear(2026, closedMonths: 1), [combination], [Rule(AccountRoles.Inventory, new PostingKeys(TradeGoods), from: "2026-02-01")]);

        Assert.Empty(gaps);
    }

    [Fact]
    public void P5_5_a_gap_that_spans_a_Closed_period_after_the_horizon_start_is_split_around_it()
    {
        CheckedCombination combination = Inventory(TradeGoods);
        List<HorizonPeriod> periods = [Period("2026-02-01", "2026-02-28"), Period("2026-03-01", "2026-03-31", closed: true), Period("2026-04-01", "2026-04-30")];

        IReadOnlyList<PostingProfileGap> gaps = Find(periods, [combination], []);

        Assert.Equal([Gap(combination, "2026-02-01", "2026-03-01"), Gap(combination, "2026-04-01", null)], gaps);
    }

    [Fact]
    public void P5_5_a_rule_missing_only_inside_a_Closed_period_is_no_gap()
    {
        CheckedCombination combination = Inventory(TradeGoods);
        List<HorizonPeriod> periods = [Period("2026-02-01", "2026-02-28"), Period("2026-03-01", "2026-03-31", closed: true), Period("2026-04-01", "2026-04-30")];
        PostingRuleCandidate before = Rule(AccountRoles.Inventory, new PostingKeys(TradeGoods), from: "2026-01-01", to: "2026-03-10");
        PostingRuleCandidate after = Rule(AccountRoles.Inventory, new PostingKeys(TradeGoods), from: "2026-03-20");

        Assert.Empty(Find(periods, [combination], [before, after]));
    }

    [Fact]
    public void P5_5_dates_between_two_fiscal_years_are_inside_the_horizon()
    {
        CheckedCombination combination = Inventory(TradeGoods);
        List<HorizonPeriod> periods = [Period("2026-01-01", "2026-12-31"), Period("2027-03-01", "2027-03-31")];
        PostingRuleCandidate fy2026 = Rule(AccountRoles.Inventory, new PostingKeys(TradeGoods), from: "2026-01-01", to: "2027-01-01");
        PostingRuleCandidate fy2027 = Rule(AccountRoles.Inventory, new PostingKeys(TradeGoods), from: "2027-03-01");

        IReadOnlyList<PostingProfileGap> gaps = Find(periods, [combination], [fy2026, fy2027]);

        Assert.Equal([Gap(combination, "2027-01-01", "2027-03-01")], gaps);
    }

    // 4. Gap reporting (RR-144, D-49).

    [Fact]
    public void RR_144_a_rule_that_ends_leaves_an_open_ended_gap_from_its_valid_to()
    {
        CheckedCombination combination = Inventory(TradeGoods);

        IReadOnlyList<PostingProfileGap> gaps = Find(CalendarYear(2026), [combination], [Rule(AccountRoles.Inventory, new PostingKeys(TradeGoods), to: "2026-07-01")]);

        PostingProfileGap gap = Assert.Single(gaps);
        Assert.Equal(Gap(combination, "2026-07-01", null), gap);
        Assert.Equal("company SE01, role INVENTORY, item group TRADE_GOODS, from 2026-07-01 (open-ended)", gap.Describe());
    }

    [Fact]
    public void RR_144_a_rule_that_starts_after_the_horizon_start_leaves_a_gap_up_to_its_valid_from_exclusive()
    {
        CheckedCombination combination = Inventory(TradeGoods);

        IReadOnlyList<PostingProfileGap> gaps = Find(CalendarYear(2026, closedMonths: 1), [combination], [Rule(AccountRoles.Inventory, new PostingKeys(TradeGoods), from: "2026-05-15")]);

        PostingProfileGap gap = Assert.Single(gaps);
        Assert.Equal(Gap(combination, "2026-02-01", "2026-05-15"), gap);
        Assert.Equal("company SE01, role INVENTORY, item group TRADE_GOODS, from 2026-02-01 to 2026-05-15 (exclusive)", gap.Describe());
    }

    [Fact]
    public void RR_144_adjacent_failing_segments_merge_into_one_gap()
    {
        CheckedCombination combination = Inventory(TradeGoods);
        PostingRuleCandidate blockedSpring = Rule(AccountRoles.Inventory, new PostingKeys(TradeGoods), MasterDataStatus.Blocked, from: "2026-03-01", to: "2026-05-01");
        PostingRuleCandidate blockedSummer = Rule(AccountRoles.Inventory, new PostingKeys(TradeGoods), MasterDataStatus.Inactive, from: "2026-05-01", to: "2026-07-01");
        PostingRuleCandidate activeFromJuly = Rule(AccountRoles.Inventory, new PostingKeys(TradeGoods), from: "2026-07-01");

        IReadOnlyList<PostingProfileGap> gaps = Find(CalendarYear(2026), [combination], [blockedSpring, blockedSummer, activeFromJuly]);

        Assert.Equal([Gap(combination, "2026-01-01", "2026-07-01")], gaps);
    }

    [Fact]
    public void RR_144_D_49_a_non_Active_account_at_the_winning_rule_is_a_gap_without_falling_back()
    {
        CheckedCombination combination = new(AccountRoles.InventoryAdjustment, new PostingKeys(TradeGoods, ReasonCode: ReasonCode.Scrap));
        PostingRuleCandidate fallback = Rule(AccountRoles.InventoryAdjustment, new PostingKeys(TradeGoods));
        PostingRuleCandidate blockedWinner = Rule(AccountRoles.InventoryAdjustment, new PostingKeys(TradeGoods, ReasonCode: ReasonCode.Scrap), MasterDataStatus.Blocked, from: "2026-04-01", to: "2026-06-01");

        IReadOnlyList<PostingProfileGap> gaps = Find(CalendarYear(2026), [combination], [fallback, blockedWinner]);

        Assert.Equal([Gap(combination, "2026-04-01", "2026-06-01")], gaps);
    }

    [Fact]
    public void RR_144_gaps_are_reported_per_combination_in_the_order_given_and_rules_of_other_roles_are_ignored()
    {
        CheckedCombination trade = Inventory(TradeGoods);
        CheckedCombination freight = Inventory(Freight);
        PostingRuleCandidate tradeRule = Rule(AccountRoles.Inventory, new PostingKeys(TradeGoods), to: "2026-09-01");
        PostingRuleCandidate otherRole = Rule(AccountRoles.InventoryAdjustment, new PostingKeys(Freight));

        IReadOnlyList<PostingProfileGap> gaps = Find(CalendarYear(2026), [freight, trade], [tradeRule, otherRole]);

        Assert.Equal([Gap(freight, "2026-01-01", null), Gap(trade, "2026-09-01", null)], gaps);
    }

    // 5. Combinations (P5-5).

    [Fact]
    public void P5_5_Combinations_INVENTORY_gives_one_combination_for_the_group()
    {
        CheckedCombination combination = Assert.Single(PostingProfileGaps.Combinations(AccountRoles.Inventory, TradeGoods));

        Assert.Equal(new CheckedCombination(AccountRoles.Inventory, new PostingKeys(TradeGoods)), combination);
    }

    [Fact]
    public void P5_5_Combinations_INVENTORY_ADJUSTMENT_gives_one_combination_per_reason_code()
    {
        List<CheckedCombination> combinations = [.. PostingProfileGaps.Combinations(AccountRoles.InventoryAdjustment, TradeGoods)];

        Assert.Equal(4, combinations.Count);
        Assert.Equal(
            Enum.GetValues<ReasonCode>().Select(reason => new CheckedCombination(AccountRoles.InventoryAdjustment, new PostingKeys(TradeGoods, ReasonCode: reason))),
            combinations);
    }

    [Fact]
    public void D_55_Combinations_of_a_role_keyed_by_tax_code_throws()
    {
        Assert.Throws<InvalidOperationException>(() => PostingProfileGaps.Combinations(AccountRoles.Revenue, TradeGoods).ToList());
        Assert.Throws<InvalidOperationException>(() => PostingProfileGaps.Combinations(AccountRoles.OutputVat, null).ToList());
    }

    // 6. Property: Find agrees with the resolver (D-71, RR-144, P5-5, R-MD-02).

    /// <summary>
    /// The check reports no gap exactly when the resolver finds an Active account for every combination at every breakpoint,
    /// up to the last breakpoint plus one day; every reported gap starts on a failing date and the day before its end fails.
    /// A day-by-day oracle also rebuilds the exact gap list. CsCheck draws the scenario seeds (brief, Tests).
    /// </summary>
    [Fact]
    public void D_71_RR_144_P5_5_R_MD_02_Find_reports_no_gap_exactly_when_resolution_succeeds_at_every_breakpoint() =>
        Gen.Int[1, int.MaxValue].Sample(CheckScenarios, iter: 200);

    private static void CheckScenarios(int seed)
    {
        Random random = new(seed);
        for (int iteration = 0; iteration < 5; iteration++)
        {
            Scenario scenario = Scenario.Generate(random);
            List<CheckedCombination> combinations = [.. PostingProfileGaps.Combinations(AccountRoles.InventoryAdjustment, TradeGoods)];
            IReadOnlyList<PostingProfileGap> gaps = Find(scenario.Periods, combinations, scenario.Rules);
            string context = $"seed {seed}, iteration {iteration}: {scenario}; gaps: {string.Join("; ", gaps.Select(gap => gap.Describe()))}";

            BusinessDate? start = PostingProfileGaps.HorizonStart(scenario.Periods);
            if (start is not { } horizon)
            {
                Assert.True(gaps.Count == 0, context);
                continue;
            }

            List<HorizonPeriod> closed = [.. scenario.Periods.Where(period => period.Closed)];
            bool InsideClosed(BusinessDate date) => closed.Any(period => date >= period.Start && date <= period.End);
            bool Resolves(CheckedCombination combination, BusinessDate date) =>
                AccountResolver.Resolve(combination.AccountRole, date, combination.Keys, scenario.Rules).IsSuccess;

            SortedSet<BusinessDate> points = [horizon];
            foreach (PostingRuleCandidate rule in scenario.Rules)
            {
                points.Add(rule.ValidFrom);
                if (rule.ValidTo is { } to)
                {
                    points.Add(to);
                }
            }

            foreach (HorizonPeriod period in closed)
            {
                points.Add(period.Start);
                points.Add(period.End.AddDays(1));
            }

            BusinessDate last = points.Max.AddDays(1);
            points.Add(last);
            List<BusinessDate> checkedDates = [.. points.Where(point => point >= horizon && !InsideClosed(point))];
            bool allResolve = checkedDates.All(date => combinations.All(combination => Resolves(combination, date)));

            Assert.True(allResolve == (gaps.Count == 0), $"no gap must equal all resolutions succeeding ({allResolve}); {context}");

            foreach (PostingProfileGap gap in gaps)
            {
                CheckedCombination combination = new(gap.AccountRole, gap.Keys);
                Assert.True(gap.From >= horizon && !InsideClosed(gap.From) && !Resolves(combination, gap.From), $"gap From must fail: {gap.Describe()}; {context}");
                if (gap.To is { } to)
                {
                    Assert.True(to > gap.From, $"gap must not be empty: {gap.Describe()}; {context}");
                    Assert.True(!Resolves(combination, to.AddDays(-1)) && !InsideClosed(to.AddDays(-1)), $"day before gap To must fail: {gap.Describe()}; {context}");
                }
            }

            // Day-by-day oracle: every date from the horizon start to the last breakpoint plus one day, outside Closed periods.
            List<PostingProfileGap> expected = [];
            foreach (CheckedCombination combination in combinations)
            {
                BusinessDate? from = null;
                for (BusinessDate day = horizon; day <= last; day = day.AddDays(1))
                {
                    bool failing = !InsideClosed(day) && !Resolves(combination, day);
                    if (failing)
                    {
                        from ??= day;
                    }
                    else if (from is { } open)
                    {
                        expected.Add(new PostingProfileGap(CompanyId, CompanyCode, combination.AccountRole, combination.Keys, open, day));
                        from = null;
                    }
                }

                if (from is { } openEnded)
                {
                    expected.Add(new PostingProfileGap(CompanyId, CompanyCode, combination.AccountRole, combination.Keys, openEnded, null));
                }
            }

            Assert.True(expected.SequenceEqual(gaps), $"expected {string.Join("; ", expected.Select(gap => gap.Describe()))}; {context}");
        }
    }

    private sealed record Scenario(List<HorizonPeriod> Periods, List<PostingRuleCandidate> Rules)
    {
        private static readonly DateOnly Origin = new(2026, 1, 1);

        public static Scenario Generate(Random random)
        {
            List<HorizonPeriod> periods = [];
            DateOnly cursor = Origin.AddMonths(random.Next(0, 6));
            int periodCount = random.Next(1, 5);
            for (int index = 0; index < periodCount; index++)
            {
                if (index > 0 && random.Next(3) == 0)
                {
                    cursor = cursor.AddMonths(random.Next(1, 7));
                }

                DateOnly end = cursor.AddMonths(random.Next(1, 4)).AddDays(-1);
                periods.Add(new HorizonPeriod(new BusinessDate(cursor), new BusinessDate(end), random.Next(3) == 0));
                cursor = end.AddDays(1);
            }

            List<PostingRuleCandidate> rules = [];

            // Half the scenarios start from an open-ended Active rule with no keys, so complete profiles occur often.
            if (random.Next(2) == 0)
            {
                rules.Add(new PostingRuleCandidate(Guid.NewGuid(), AccountRoles.InventoryAdjustment, PostingKeys.None, ActiveAccount, MasterDataStatus.Active, new BusinessDate(Origin.AddDays(-400)), null));
            }

            int ruleCount = random.Next(0, 7);
            ReasonCode[] reasons = Enum.GetValues<ReasonCode>();
            for (int index = 0; index < ruleCount; index++)
            {
                Code? group = random.Next(2) == 0 ? TradeGoods : null;
                ReasonCode? reason = random.Next(5) is var pick && pick < reasons.Length ? reasons[pick] : null;
                MasterDataStatus status = random.Next(4) == 0 ? MasterDataStatus.Blocked : MasterDataStatus.Active;
                DateOnly from = Origin.AddDays(random.Next(-120, 3 * 365));
                DateOnly? to = random.Next(2) == 0 ? from.AddDays(random.Next(1, 2 * 365)) : null;
                PostingRuleCandidate rule = new(
                    Guid.NewGuid(),
                    AccountRoles.InventoryAdjustment,
                    new PostingKeys(group, ReasonCode: reason),
                    status == MasterDataStatus.Active ? ActiveAccount : BlockedAccount,
                    status,
                    new BusinessDate(from),
                    to is { } end ? new BusinessDate(end) : null);

                // R-MD-02: two rules with the same keys are never valid at the same time; drop an overlapping one.
                bool overlaps = rules.Any(existing => existing.Keys == rule.Keys && Overlap(existing, rule));
                if (!overlaps)
                {
                    rules.Add(rule);
                }
            }

            // A rule of another role must never influence the INVENTORY_ADJUSTMENT combinations.
            if (random.Next(2) == 0)
            {
                rules.Add(new PostingRuleCandidate(Guid.NewGuid(), AccountRoles.Inventory, new PostingKeys(TradeGoods), ActiveAccount, MasterDataStatus.Active, new BusinessDate(Origin.AddDays(-400)), null));
            }

            return new Scenario(periods, rules);
        }

        private static bool Overlap(PostingRuleCandidate left, PostingRuleCandidate right) =>
            (left.ValidTo is null || right.ValidFrom < left.ValidTo.Value) && (right.ValidTo is null || left.ValidFrom < right.ValidTo.Value);

        public override string ToString() =>
            "periods [" + string.Join(", ", Periods.Select(period => $"{period.Start}..{period.End}{(period.Closed ? " Closed" : string.Empty)}")) + "], rules ["
            + string.Join(", ", Rules.Select(rule => $"{rule.AccountRole} {rule.Keys.Describe()} {rule.AccountStatus} {rule.ValidFrom}..{(rule.ValidTo is { } to ? to.ToString() : "open")}")) + "]";
    }
}
