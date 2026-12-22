using eQuantic.Core.Data.Evolution;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.MySql.Extensions;
using eQuantic.Core.Data.MySql.Repository;
using eQuantic.Core.Data.Repository;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.MariaDb;
using eQuantic.Core.Data.Relational.Extensions;

namespace eQuantic.Core.Data.MySql.Tests;

/// <summary>
///     Exercises the MariaDB dialect against a real server: the same MySQL engine and driver, plus
///     <c>INSERT … RETURNING</c> — generated keys are read back into the entities, the capability the MySQL
///     dialect honestly rejects. The fixture boots its own container and shares one schema across its tests.
/// </summary>
[TestFixture]
public sealed class MariaDbTests
{
    private MariaDbContainer? _container;
    private ServiceProvider? _provider;
    private IServiceScope? _scope;
    private Exception? _startupError;
    private readonly CommandCapture _commands = new();

    [OneTimeSetUp]
    public async Task StartAsync()
    {
        try
        {
            _container = new MariaDbBuilder().Build();
            await _container.StartAsync();

            var services = new ServiceCollection();
            // The bulk-load scenario rides LOAD DATA LOCAL INFILE, which the client opts into here.
            var connectionString = new MySqlConnector.MySqlConnectionStringBuilder(_container.GetConnectionString())
            {
                AllowLoadLocalInfile = true,
            }.ConnectionString;
            services.AddMariaDbDatabase(connectionString, model => TestSchema.ConfigureMariaDb(ReadShapesSchema.Configure(model)));
            // Contributed after the database this time: the appointments' table composes into its model all the same.
            services.AddRelationalModel(model => MomentSchema.Configure(model));
            services.AddRelationalModel(model => JsonTextSchema.Configure(model));
            services.AddRelationalModel(model => ScalarListSchema.Configure(model));
            services.AddRelationalModel(model => RowClaimSchema.Configure(model));
            services.AddMySqlRepositories();
            services.AddMySqlMigrations(typeof(MariaDbTests).Assembly);
            _commands.Register(services);
            _provider = services.BuildServiceProvider();
            _scope = _provider.CreateScope();
            await _scope.ServiceProvider.GetRequiredService<IMigrationRunner>().RunAsync();
        }
        catch (Exception ex)
        {
            _startupError = ex;
        }
    }

    /// <summary>The databases the migration-run scenarios created, each a provider of its own.</summary>
    private readonly List<ServiceProvider> _runDatabases = [];

    /// <summary>
    ///     A fresh database on the fixture's server, with no migration run and the scenarios' entities in its model: the
    ///     migration-run scenarios need one each, where the rest of the fixture shares one schema.
    /// </summary>
    private Task<Func<IServiceScope>> NewRunDatabaseAsync() => NewDatabaseAsync(MigrationRunScenarios.Register);

    /// <summary>A fresh database on the fixture's server, with no migration run and the given entities in its model.</summary>
    private async Task<Func<IServiceScope>> NewDatabaseAsync(Action<IServiceCollection> register)
    {
        var name = "runs_" + Guid.NewGuid().ToString("N");
        var builder = new MySqlConnector.MySqlConnectionStringBuilder(_container!.GetConnectionString()) { UserID = "root" };
        await using (var connection = new MySqlConnector.MySqlConnection(builder.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE DATABASE {name}";
            await command.ExecuteNonQueryAsync();
        }

        builder.Database = name;
        var services = new ServiceCollection();
        services.AddMariaDbDatabase(builder.ConnectionString, _ => { });
        register(services);
        services.AddMySqlRepositories();
        services.AddMySqlMigrations(typeof(MariaDbTests).Assembly);
        var provider = services.BuildServiceProvider();
        _runDatabases.Add(provider);
        return provider.CreateScope;
    }

    [OneTimeTearDown]
    public async Task StopAsync()
    {
        foreach (var provider in _runDatabases)
        {
            await provider.DisposeAsync();
        }

        _scope?.Dispose();
        _provider?.Dispose();
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    [SetUp]
    public void RequireDocker()
    {
        if (_startupError is not null)
        {
            Assert.Ignore($"MariaDB test container is unavailable (Docker required): {_startupError.Message}");
        }
    }

    private IServiceScope NewScope() => _provider!.CreateScope();

    // ---------------------------------------------------------------- write outcomes (the same scenarios as MySQL)

    [Test]
    public Task An_upsert_advances_a_token_the_row_holds_unset() => WriteOutcomeScenarios.UpsertAdvancesAnUnsetToken(NewScope);

    [Test]
    public Task A_set_based_update_stamps_through_the_member_s_converter() =>
        WriteOutcomeScenarios.SetBasedUpdateStampsThroughTheConverter(NewScope);

    [Test]
    public Task An_upsert_inserts_then_updates() => WriteOutcomeScenarios.UpsertInsertsThenUpdates(NewScope);

    [Test]
    public async Task An_insert_waits_for_the_update_that_frees_its_value() =>
        await FlushOrderScenarios.AnInsertWaitsForTheUpdateThatFreesItsValue(await NewDatabaseAsync(FlushOrderScenarios.Register));

    [Test]
    public async Task An_insert_waits_for_the_delete_that_frees_its_value() =>
        await FlushOrderScenarios.AnInsertWaitsForTheDeleteThatFreesItsValue(await NewDatabaseAsync(FlushOrderScenarios.Register));

    [Test]
    public async Task A_filtered_value_is_freed_before_it_is_taken() =>
        await FlushOrderScenarios.AFilteredValueIsFreedBeforeItIsTaken(await NewDatabaseAsync(FlushOrderScenarios.Register));

    [Test]
    public async Task The_rows_that_reference_a_waiting_insert_wait_with_it() =>
        await FlushOrderScenarios.TheRowsThatReferenceAWaitingInsertWaitWithIt(await NewDatabaseAsync(FlushOrderScenarios.Register));

    [Test]
    public async Task An_update_that_needs_the_new_row_runs_after_it() =>
        await FlushOrderScenarios.AnUpdateThatNeedsTheNewRowRunsAfterIt(await NewDatabaseAsync(FlushOrderScenarios.Register));

    [Test]
    public async Task A_row_is_replaced_and_the_old_one_deleted() =>
        await FlushOrderScenarios.ARowIsReplacedAndTheOldOneDeleted(await NewDatabaseAsync(FlushOrderScenarios.Register));

    [Test]
    public async Task A_row_added_and_then_modified_in_one_commit() =>
        await FlushOrderScenarios.ARowAddedAndThenModifiedInOneCommit(await NewDatabaseAsync(FlushOrderScenarios.Register));

    [Test]
    public async Task Two_rows_that_exchange_a_value_are_refused() =>
        await FlushOrderScenarios.TwoRowsThatExchangeAValueAreRefused(await NewDatabaseAsync(FlushOrderScenarios.Register));

    [Test]
    public async Task A_taken_value_nothing_frees_is_refused_plainly() =>
        await FlushOrderScenarios.ATakenValueNothingFreesIsRefusedPlainly(await NewDatabaseAsync(FlushOrderScenarios.Register));

    [Test]
    public Task A_json_text_member_round_trips() => JsonTextScenarios.JsonTextRoundTrips(NewScope);

    [Test]
    public Task A_set_based_update_writes_json() => JsonTextScenarios.ASetBasedUpdateWritesJson(NewScope);

    [Test]
    public Task An_upsert_and_a_bulk_insert_of_json_text_write_json() => JsonTextScenarios.AnUpsertAndABulkInsertWriteJson(NewScope);

    [Test]
    public Task What_is_not_json_is_refused() => JsonTextScenarios.WhatIsNotJsonIsRefused(NewScope);

    [Test]
    public Task Every_scalar_round_trips() => ScalarListScenarios.EveryScalarRoundTrips(NewScope);

    [Test]
    public Task Null_stays_null_and_empty_stays_empty() => ScalarListScenarios.NullStaysNullAndEmptyStaysEmpty(NewScope);

    [Test]
    public Task A_set_based_update_replaces_the_list() => ScalarListScenarios.ASetBasedUpdateReplacesTheList(NewScope);

    [Test]
    public Task Adding_to_a_json_list_in_a_set_based_update_is_refused() => ScalarListScenarios.AddingToAJsonListInASetBasedUpdateIsRefused(NewScope);

    [Test]
    public Task An_upsert_and_a_bulk_insert_write_lists() => ScalarListScenarios.AnUpsertAndABulkInsertWriteLists(NewScope);

    [Test]
    public Task A_projection_and_raw_sql_read_lists() => ScalarListScenarios.AProjectionAndRawSqlReadLists(NewScope);

    [Test]
    public Task An_array_member_takes_contains() => ScalarListScenarios.AnArrayMemberTakesContains(NewScope);

    [Test]
    public Task Text_compares_exactly() => ScalarListScenarios.TextComparesExactly(NewScope);

    [Test]
    public Task A_null_list_matches_neither_the_test_nor_its_negation() => ScalarListScenarios.ANullListMatchesNeitherTheTestNorItsNegation(NewScope);

    [Test]
    public Task Every_scalar_is_found_in_its_list() => ScalarListScenarios.EveryScalarIsFoundInItsList(NewScope);

    [Test]
    public Task What_is_not_a_list_is_not_searched() => ScalarListScenarios.WhatIsNotAListIsNotSearched(NewScope);

    [Test]
    public async Task A_required_list_is_added_with_its_default() =>
        await ScalarListScenarios.ARequiredListIsAddedWithItsDefault(await NewDatabaseAsync(ScalarListScenarios.RegisterPreset));

    [Test]
    public Task Two_row_claims_never_share_a_row() => RowClaimScenarios.TwoClaimsNeverShareARow(NewScope);

    [Test]
    public Task A_row_claim_against_held_rows_returns_none_at_once() => RowClaimScenarios.AClaimAgainstHeldRowsReturnsNoneAtOnce(NewScope);

    [Test]
    public async Task A_baseline_adopts_tables_that_exist() =>
        await MigrationRunScenarios.ABaselineAdoptsTablesThatExist(await NewRunDatabaseAsync());

    [Test]
    public async Task A_baseline_runs_where_no_table_exists() =>
        await MigrationRunScenarios.ABaselineRunsWhereNoTableExists(await NewRunDatabaseAsync());

    [Test]
    public async Task A_baseline_finding_part_of_its_schema_is_refused() =>
        await MigrationRunScenarios.ABaselineFindingPartOfItsSchemaIsRefused(await NewRunDatabaseAsync());

    [Test]
    public async Task A_baseline_that_changes_data_is_refused() =>
        await MigrationRunScenarios.ABaselineThatChangesDataIsRefused(await NewRunDatabaseAsync());

    [Test]
    public async Task A_failing_migration_leaves_its_ddl_on_mariadb() =>
        await MigrationRunScenarios.AFailingMigrationLeavesNothingWhereDdlIsTransactional(await NewRunDatabaseAsync());

    [Test]
    public async Task A_cascade_deletes_the_dependents() =>
        await ConstraintScenarios.ACascadeDeletesTheDependents(await NewDatabaseAsync(ConstraintScenarios.Register));

    [Test]
    public async Task Set_null_keeps_the_dependent() =>
        await ConstraintScenarios.SetNullKeepsTheDependent(await NewDatabaseAsync(ConstraintScenarios.Register));

    [Test]
    public async Task A_row_that_points_nowhere_is_refused() =>
        await ConstraintScenarios.ARowThatPointsNowhereIsRefused(await NewDatabaseAsync(ConstraintScenarios.Register));

    [Test]
    public async Task A_flush_deletes_dependents_before_their_principal() =>
        await ConstraintScenarios.AFlushDeletesDependentsBeforeTheirPrincipal(await NewDatabaseAsync(ConstraintScenarios.Register));

    [Test]
    public async Task A_flush_moves_a_reference_off_a_row_before_deleting_it() =>
        await ConstraintScenarios.AFlushMovesAReferenceOffARowBeforeDeletingIt(await NewDatabaseAsync(ConstraintScenarios.Register));

    [Test]
    public async Task A_check_refuses_a_write_that_breaks_it() =>
        await ConstraintScenarios.ACheckRefusesAWriteThatBreaksIt(await NewDatabaseAsync(ConstraintScenarios.Register));

    [Test]
    public async Task A_named_composite_index() =>
        await ConstraintScenarios.ANamedFilteredCompositeIndex(await NewDatabaseAsync(ConstraintScenarios.Register));

    [Test]
    public async Task Evolution_steps_hold_on_a_database_created_from_the_newer_model() =>
        await ConstraintScenarios.EvolutionStepsHoldOnADatabaseCreatedFromTheNewerModel(await NewDatabaseAsync(ConstraintScenarios.Register));

    [Test]
    public async Task Evolution_steps_still_apply_on_a_database_created_from_the_older_model() =>
        await ConstraintScenarios.EvolutionStepsStillApplyOnADatabaseCreatedFromTheOlderModel(await NewDatabaseAsync(ConstraintScenarios.Register));

    [Test]
    public async Task Text_that_differs_by_case_or_accent_is_two_texts() =>
        await TextAndSizeScenarios.TextThatDiffersByCaseOrAccentIsTwoTexts(await NewDatabaseAsync(TextAndSizeScenarios.Register));

    [Test]
    public async Task Text_sorts_as_its_comparison_says() =>
        await TextAndSizeScenarios.TextSortsAsItsComparisonSays(await NewDatabaseAsync(TextAndSizeScenarios.Register));

    [Test]
    public async Task Text_that_only_looks_the_same_is_another_text() =>
        await TextAndSizeScenarios.TextThatOnlyLooksTheSameIsAnotherText(await NewDatabaseAsync(TextAndSizeScenarios.Register));

    [Test]
    public async Task An_upsert_finds_the_text_it_was_given() =>
        await TextAndSizeScenarios.AnUpsertFindsTheTextItWasGiven(await NewDatabaseAsync(TextAndSizeScenarios.Register));

    [Test]
    public async Task A_unique_index_keeps_missing_values_apart() =>
        await TextAndSizeScenarios.AUniqueIndexKeepsMissingValuesApart(await NewDatabaseAsync(TextAndSizeScenarios.Register));

    [Test]
    public async Task Sizes_the_engine_cannot_keep_are_its_unbounded_types() =>
        await TextAndSizeScenarios.SizesTheEngineCannotKeepAreItsUnboundedTypes(await NewDatabaseAsync(TextAndSizeScenarios.Register));

    [Test]
    public async Task The_drift_check_knows_what_the_migrations_create() =>
        await TextAndSizeScenarios.TheDriftCheckKnowsWhatTheMigrationsCreate(await NewDatabaseAsync(TextAndSizeScenarios.Register));

    [Test]
    public async Task A_unique_index_compares_the_rows_its_filter_takes() =>
        await FilteredIndexScenarios.AUniqueIndexComparesTheRowsItsFilterTakes(await NewDatabaseAsync(FilteredIndexScenarios.Register));

    [Test]
    public async Task A_row_that_stops_matching_the_filter_frees_its_key() =>
        await FilteredIndexScenarios.ARowThatStopsMatchingTheFilterFreesItsKey(await NewDatabaseAsync(FilteredIndexScenarios.Register));

    [Test]
    public async Task An_index_is_created_over_the_rows_already_there() =>
        await FilteredIndexScenarios.AnIndexIsCreatedOverTheRowsAlreadyThere(await NewDatabaseAsync(FilteredIndexScenarios.Register));

    [Test]
    public async Task What_holds_the_filter_is_no_column_of_the_model() =>
        await FilteredIndexScenarios.WhatHoldsTheFilterIsNoColumnOfTheModel(await NewDatabaseAsync(FilteredIndexScenarios.Register));

    [Test]
    public async Task A_column_under_the_index_is_restated() =>
        await FilteredIndexScenarios.AColumnUnderTheIndexIsRestated(await NewDatabaseAsync(FilteredIndexScenarios.Register));

    [Test]
    public async Task A_generated_key_comes_back_into_the_row_it_numbered() =>
        await GeneratedKeyScenarios.EachRowTakesItsOwnKey(await NewDatabaseAsync(GeneratedKeyScenarios.Register));

    [Test]
    public async Task Keys_generated_at_once_are_not_mixed() =>
        await GeneratedKeyScenarios.KeysTakenAtOnceAreNotMixed(await NewDatabaseAsync(GeneratedKeyScenarios.Register));

    [Test]
    public async Task An_empty_database_has_no_applied_migration() =>
        await TextAndSizeScenarios.AnEmptyDatabaseHasNoAppliedMigration(await NewDatabaseAsync(TextAndSizeScenarios.Register));

    [Test]
    public async Task A_resized_column_takes_its_comparison_and_stays_required() =>
        await TextAndSizeScenarios.AResizedColumnTakesItsComparisonAndStaysRequired(await NewDatabaseAsync(TextAndSizeScenarios.RegisterBefore));

    [Test]
    public async Task Two_migration_runners_started_together_apply_each_migration_once() =>
        await MigrationRunScenarios.TwoRunnersStartedTogetherApplyEachMigrationOnce(await NewRunDatabaseAsync());

    [Test]
    public Task An_upsert_on_a_compound_unique_key_applies_the_update_and_keeps_the_first_key() =>
        WriteOutcomeScenarios.UpsertOnCompoundUniqueKeyWithUpdate(NewScope);

    [Test]
    public Task Ten_concurrent_upserts_of_one_target_leave_one_row_and_none_fails() => WriteOutcomeScenarios.UpsertRace(NewScope);

    [Test]
    public Task An_upsert_takes_store_generated_values_on_insert_and_never_writes_them_on_update() =>
        WriteOutcomeScenarios.UpsertKeepsStoreGeneratedMembers(NewScope);

    [Test]
    public Task A_conflict_filter_restricts_the_target() => WriteOutcomeScenarios.UpsertWithConflictFilter(NewScope);

    [Test]
    public Task Inserting_many_skips_the_rows_already_there() => WriteOutcomeScenarios.InsertManySkipsDuplicates(NewScope);

    [Test]
    public Task Inserting_many_without_skipping_fails_on_a_taken_key_and_writes_nothing() =>
        WriteOutcomeScenarios.InsertManyWithoutSkippingFails(NewScope);

    [Test]
    public Task A_staged_insert_of_a_taken_key_fails_the_commit_atomically() =>
        WriteOutcomeScenarios.StagedInsertOfTakenKeyFailsTheCommit(NewScope);

    [Test]
    public Task A_unique_index_other_than_the_key_is_named_on_every_write_path() => WriteOutcomeScenarios.UniqueIndexIsNamed(NewScope);

    [Test]
    public Task Two_concurrent_compare_and_sets_match_once() => WriteOutcomeScenarios.CompareAndSet(NewScope);

    [Test]
    public Task A_set_based_write_counts_the_rows_it_matched() => WriteOutcomeScenarios.MatchedNotModified(NewScope);

    [Test]
    public Task Two_concurrent_increments_read_their_own_values() => WriteOutcomeScenarios.IncrementAndRead(NewScope);

    [Test]
    public Task A_member_scoped_modify_leaves_the_other_members() => WriteOutcomeScenarios.PartialModifyKeepsOtherMembers(NewScope);

    [Test]
    public Task A_stored_null_reads_as_null_in_a_member_that_starts_with_a_value() => WriteOutcomeScenarios.StoredNullReadsAsNull(NewScope);

    [Test]
    public Task A_bulk_load_of_a_taken_key_fails() => WriteOutcomeScenarios.BulkInsertOfTakenKeyFails(NewScope);

    [Test]
    public Task An_upsert_on_a_generated_key_updates_the_row_holding_it() => WriteOutcomeScenarios.UpsertOnGeneratedKey(NewScope);

    [Test]
    public Task A_conflict_filter_with_a_value_holds_past_the_prepared_statement_threshold() =>
        WriteOutcomeScenarios.ConflictFilterWithAValue(NewScope);

    [Test]
    public Task Two_concurrent_upserts_in_explicit_transactions_both_succeed() =>
        WriteOutcomeScenarios.UpsertsInExplicitTransactions(NewScope);

    [Test]
    public Task Ten_concurrent_upserts_of_a_missing_target_in_explicit_transactions_all_succeed() =>
        WriteOutcomeScenarios.UpsertRaceInExplicitTransactions(NewScope);

    [Test]
    public Task Ten_concurrent_upserts_of_one_target_written_in_different_cases_take_one_lock() =>
        WriteOutcomeScenarios.UpsertRaceInExplicitTransactions(NewScope, mixedCase: true);

    [Test]
    public Task An_upsert_target_lock_is_the_targets_alone_and_ends_with_its_transaction() =>
        WriteOutcomeScenarios.UpsertTargetLocksAreTheTargetsAlone(NewScope);

    [Test]
    public Task A_bulk_load_of_a_taken_key_inside_a_transaction_writes_nothing() =>
        WriteOutcomeScenarios.BulkInsertOfTakenKeyInsideATransaction(NewScope);

    [Test]
    public Task Keys_first_writes_past_the_parameter_limit_bind_within_it() =>
        WriteOutcomeScenarios.KeysFirstWritesPastTheParameterLimit(NewScope, _commands,
            _scope!.ServiceProvider.GetRequiredService<eQuantic.Core.Data.Relational.SqlDialect>().MaxParameters);

    // ---------------------------------------------------------------- query predicates (the same scenarios as MySQL)

    [Test]
    public Task Any_with_a_condition() => QueryPredicateScenarios.AnyWithACondition(NewScope);

    [Test]
    public Task A_reference_member_in_a_set_based_delete() => QueryPredicateScenarios.ReferenceMemberInSetBasedDelete(NewScope);

    [Test]
    public Task No_related_row() => QueryPredicateScenarios.NoRelatedRow(NewScope);

    [Test]
    public void A_relation_test_reading_the_entity_is_refused() => QueryPredicateScenarios.CorrelationIsRefused(NewScope);

    [Test]
    public void An_upsert_s_conflict_filter_across_a_relation_is_refused() => QueryPredicateScenarios.ConflictFilterAcrossARelationIsRefused(NewScope);

    [Test]
    public void Explain_names_the_correlated_exists() => QueryPredicateScenarios.ExplainNamesTheMechanism(NewScope);

    [Test]
    public Task Text_is_matched_without_regard_to_case() => QueryPredicateScenarios.TextWithoutRegardToCase(NewScope);

    [Test]
    public Task An_array_and_a_list_are_tested_with_Contains() => QueryPredicateScenarios.ArrayAndListContains(NewScope);

    [Test]
    public Task A_self_referencing_relation_in_set_based_writes() => QueryPredicateScenarios.SelfReferencingRelationInSetBasedWrites(NewScope);

    [Test]
    public Task A_self_referencing_relation_inside_a_transaction() => QueryPredicateScenarios.SelfReferencingRelationInsideATransaction(NewScope);

    [Test]
    public Task Labels_compare_and_order_by_their_members_values() => QueryPredicateScenarios.LabelsCompareAndOrderByValue(NewScope);

    [Test]
    public Task A_negated_text_equality_keeps_the_rows_whose_member_is_null() => QueryPredicateScenarios.NegatedTextEqualityKeepsNull(NewScope);

    [Test]
    public Task A_folded_text_compared_with_null_is_the_member_s_null_test() => QueryPredicateScenarios.FoldedTextAgainstNullIsTheMemberNullTest(NewScope);

    [Test]
    public void A_relation_condition_in_a_delegate_is_refused() => QueryPredicateScenarios.RelationConditionInADelegateIsRefused(NewScope);

    [Test]
    public Task A_minimum_and_a_maximum_of_labels_answer_by_value() => QueryPredicateScenarios.LabelAggregatesAnswerByValue(NewScope);

    [Test]
    public Task A_group_keyed_by_labels_has_by_value() => QueryPredicateScenarios.LabelGroupsKeyAndHaveByValue(NewScope);

    [Test]
    public Task A_union_ordered_by_labels_orders_by_value() => QueryPredicateScenarios.LabelUnionOrdersByValue(NewScope);

    // ---------------------------------------------------------------- generated keys

    [Test]
    public async Task Generated_keys_are_read_back_with_returning()
    {
        var repo = _scope!.ServiceProvider.GetRequiredService<IAsyncRepository<Ticket, long>>();
        var uow = _scope.ServiceProvider.GetRequiredService<MySqlDefaultUnitOfWork>();

        var first = new Ticket { Label = "one" };
        var second = new Ticket { Label = "two" };
        await repo.AddAsync(first);
        await repo.AddAsync(second);
        await uow.CommitAsync();

        Assert.That(first.Id, Is.GreaterThan(0), "RETURNING backfilled the identity — the capability MySQL rejects");
        Assert.That(second.Id, Is.GreaterThan(first.Id));
        Assert.That((await repo.GetAsync(second.Id))!.Label, Is.EqualTo("two"));
    }

    [Test]
    public async Task Round_trip_and_pushdown_run_on_the_shared_engine()
    {
        var repo = _scope!.ServiceProvider.GetRequiredService<IAsyncRepository<SaleOrder, Guid>>();
        var uow = _scope.ServiceProvider.GetRequiredService<MySqlDefaultUnitOfWork>();

        var marker = Guid.NewGuid().ToString("N")[..12];
        await repo.AddAsync(new SaleOrder
        {
            Id = Guid.NewGuid(),
            Customer = marker,
            Total = 12.5m,
            Status = "open",
            CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        });
        await uow.CommitAsync();

        var found = await repo.GetFilteredAsync(x => x.Customer == marker || x.Total > 9999m);
        Assert.That(found.Single().Total, Is.EqualTo(12.5m), "native OR pushdown over the MariaDB dialect");
    }

    private IAsyncRepository<RunRecord, Guid> Runs => _scope!.ServiceProvider.GetRequiredService<IAsyncRepository<RunRecord, Guid>>();

    private Task Commit() => _scope!.ServiceProvider.GetRequiredService<MySqlDefaultUnitOfWork>().CommitAsync();

    private async Task<object?> Scalar(string sql)
    {
        await using var command = _scope!.ServiceProvider.GetRequiredService<System.Data.Common.DbDataSource>().CreateCommand(sql);
        return await command.ExecuteScalarAsync();
    }

    [Test]
    public Task Enums_are_stored_as_labels() => NativeTypesScenarios.EnumsAreStoredAsLabels(Runs, Commit, Scalar);

    [Test]
    public Task A_label_a_newer_version_added_reads_as_the_unknown_label_member() =>
        WithLabelsANewerVersionAdded((repo, commit) => NativeTypesScenarios.ALabelANewerVersionAddedReadsAsTheUnknownLabelMember(
            repo, commit, Scalar, NativeTypesScenarios.Allowing(Scalar)));

    [Test]
    public Task Without_an_unknown_label_member_a_label_the_enum_does_not_declare_fails_the_read_in_its_own_words() =>
        WithLabelsANewerVersionAdded((repo, commit) => NativeTypesScenarios.WithoutAnUnknownLabelMemberALabelTheEnumDoesNotDeclareFailsTheRead(
            repo, commit, Scalar, NativeTypesScenarios.Allowing(Scalar)));

    /// <summary>
    ///     Runs a scenario that widens <c>run_record</c>'s enum columns on a scope of its own, and then puts the rows and the
    ///     columns back: every test here shares one database, and the drift check reads those columns.
    /// </summary>
    private async Task WithLabelsANewerVersionAdded(Func<IAsyncRepository<RunRecord, Guid>, Func<Task>, Task> scenario)
    {
        string[] columns = ["state", "previous", "channel"];
        var definitions = new Dictionary<string, string>();
        foreach (var column in columns)
        {
            definitions[column] = await NativeTypesScenarios.ColumnDefinition(Scalar, column);
        }

        using var scope = NewScope();
        try
        {
            await scenario(scope.ServiceProvider.GetRequiredService<IAsyncRepository<RunRecord, Guid>>(),
                () => scope.ServiceProvider.GetRequiredService<MySqlDefaultUnitOfWork>().CommitAsync());
        }
        finally
        {
            await Scalar("DELETE FROM run_record WHERE state = 'paused' OR previous = 'paused' OR channel = 'push'");
            foreach (var column in columns)
            {
                await Scalar($"ALTER TABLE run_record MODIFY {column} {definitions[column]}");
            }
        }
    }

    [Test]
    public Task Json_members_round_trip() => NativeTypesScenarios.JsonMembersRoundTrip(Runs, Commit);

    [Test]
    public Task Store_generated_members_are_read_back_with_returning() =>
        NativeTypesScenarios.StoreGeneratedMembersAreTheStores(Runs, Commit, Scalar);

    [Test]
    public async Task A_generated_key_is_read_back_with_the_store_generated_members_after_it()
    {
        // Receipt's table is MariaDB's alone: MySQL numbers one column per table, so the shared setup leaves it out.
        await _scope!.ServiceProvider.GetRequiredService<IMigrationExecutor>()
            .ApplyAsync([new EnsureCollectionOperation(typeof(Receipt))]);
        var repo = _scope.ServiceProvider.GetRequiredService<IAsyncRepository<Receipt, long>>();

        var first = new Receipt { Note = "first" };
        var second = new Receipt { Note = "second" };
        await repo.AddAsync(first);
        await repo.AddAsync(second);
        await Commit();

        Assert.That(first.Id, Is.GreaterThan(0L));
        Assert.That(second.Number, Is.Not.EqualTo(first.Number));
        Assert.That(first.Number, Is.GreaterThan(0L), "the sequence object numbered it");
        Assert.That(first.IssuedAt, Is.Not.EqualTo(default(DateTime)));
        Assert.That((await repo.GetAsync(second.Id))!.Number, Is.EqualTo(second.Number), "each value went to its own member");
    }

    [Test]
    public async Task A_schema_the_engine_created_reports_no_drift()
    {
        // Receipt's table is created the same way as below, and creating it again changes nothing, so the order the
        // tests run in does not matter.
        await _scope!.ServiceProvider.GetRequiredService<IMigrationExecutor>()
            .ApplyAsync([new EnsureCollectionOperation(typeof(Receipt))]);
        var source = _scope.ServiceProvider.GetRequiredService<IDatabaseSnapshotSource>();

        var report = DriftComparer.Compare(source.Expect(), await source.ObserveAsync());

        Assert.That(report.Findings, Is.Empty,
            "labels in an ENUM, JSON as LONGTEXT, a sequence's default and the clock's must read as the dialect wrote them");
    }

    [Test]
    public async Task Members_added_as_store_generated_are_filled_in_the_rows_already_there()
    {
        // A table of its own in the fixture's database, which the shared model does not map. As root: MariaDB 10.10
        // refuses the ALTER that fills a column defaulting to a sequence's next value ("ALTER command denied … for
        // table stamps_number_seq") to a user holding ALL PRIVILEGES on the database, and runs it for root.
        var root = new MySqlConnector.MySqlConnectionStringBuilder(_container!.GetConnectionString()) { UserID = "root" }
            .ConnectionString;
        var services = new ServiceCollection();
        services.AddMariaDbDatabase(root, StoreGeneratedAdditionScenario.Configure);
        await StoreGeneratedAdditionScenario.RunAsync(root, services);
    }

    private ShapeStore Shapes => new(type => _scope!.ServiceProvider.GetRequiredService(type), Commit, _commands);

    [Test]
    public Task An_include_is_filtered_ordered_and_limited_per_parent() => ReadShapeScenarios.TheLastThreeNewestFirst(Shapes);

    [Test]
    public Task A_relation_is_counted_not_loaded() => ReadShapeScenarios.CountedNotLoaded(Shapes);

    [Test]
    public Task A_count_s_filter_crosses_the_counted_entity_s_relations() => ReadShapeScenarios.CountFilterCrossesRelations(Shapes);

    [Test]
    public Task Nulls_are_ordered_first_or_last() => ReadShapeScenarios.NullsFirstOrLast(Shapes);

    [Test]
    public Task A_page_is_read_without_its_total() => ReadShapeScenarios.TakeTenWithoutTotal(Shapes);

    [Test]
    public Task Distinct_values_of_two_members() => ReadShapeScenarios.DistinctOfTwoMembers(Shapes);

    [Test]
    public Task A_skip_without_a_take_returns_every_row_after_it() => ReadShapeScenarios.SkipWithoutTakeAndTakeWithoutSkip(Shapes);

    [Test]
    public Task A_take_of_zero_returns_nothing_without_asking_the_store() => ReadShapeScenarios.TakeZero(Shapes);

    [Test]
    public Task Includes_of_more_parents_than_one_statement_binds() => ReadShapeScenarios.IncludesPastTheParameterLimit(Shapes);
}
