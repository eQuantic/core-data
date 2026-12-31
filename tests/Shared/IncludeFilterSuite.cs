using System.Collections.Concurrent;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Modeling;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Relational.Extensions;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace eQuantic.Core.Data.IncludeFilters.Suite;

/// <summary>A shelf: the parent whose books an include loads.</summary>
public sealed class Bookcase : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [Facet(Length = 40)]
    public string Name { get; set; } = "";

    public List<Book> Books { get; set; } = [];

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>A book on a shelf, by an author (a reference), with its copies (a collection a nested path reaches).</summary>
public sealed class Book : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid BookcaseId { get; set; }

    [Facet(Length = 40)]
    public string Title { get; set; } = "";

    public int Year { get; set; }

    public bool Hidden { get; set; }

    public Guid? AuthorId { get; set; }

    public Author? Author { get; set; }

    public List<BookCopy> Copies { get; set; } = [];

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>Who wrote a book.</summary>
public sealed class Author : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [Facet(Length = 40)]
    public string Name { get; set; } = "";

    public bool Retired { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>A copy of a book, soft-deleted by the lifecycle's convention: no filter registered hides it.</summary>
public sealed class BookCopy : IEntity<Guid>, IEntityTimeEnded
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid BookId { get; set; }

    public int Number { get; set; }

    public DateTime? DeletedAt { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>
///     An include loads the related rows a read of their entity would return: its global filter applies on every relational
///     engine, in the include's own statement, however the include is written.
/// </summary>
public abstract class IncludeFilterSuite
{
    private readonly Statements _statements = new();
    private Func<IServiceScope> _newScope = null!;

    /// <summary>Opens a database of the engine under test with the given services; the suite's tables are created in it.</summary>
    protected abstract Task<Func<IServiceScope>> OpenAsync(Action<IServiceCollection> register);

    private static readonly Author Ana = new() { Name = "ana" };
    private static readonly Author Bia = new() { Name = "bia", Retired = true };
    private static readonly Bookcase First = new() { Name = "first" };
    private static readonly Bookcase Second = new() { Name = "second" };

    // The hidden book is the newest of its shelf: a limit that counted it would answer one book short.
    private static readonly Book Old = new() { BookcaseId = First.Id, Title = "old", Year = 2001, AuthorId = Ana.Id };
    private static readonly Book Middle = new() { BookcaseId = First.Id, Title = "middle", Year = 2002, AuthorId = Bia.Id };
    private static readonly Book New = new() { BookcaseId = First.Id, Title = "new", Year = 2003, AuthorId = Ana.Id };
    private static readonly Book Secret = new() { BookcaseId = First.Id, Title = "secret", Year = 2004, Hidden = true, AuthorId = Ana.Id };
    private static readonly Book Lone = new() { BookcaseId = Second.Id, Title = "lone", Year = 2005, Hidden = true, AuthorId = Bia.Id };

    private async Task OpenAsync(QueryFilters filters)
    {
        _newScope = await OpenAsync(services =>
        {
            services.AddRelationalModel(model => model
                .Entity<Bookcase>(shelf => shelf.Table("bookcases"))
                .Entity<Book>(book => book.Table("books"))
                .Entity<Author>(author => author.Table("authors"))
                .Entity<BookCopy>(copy => copy.Table("book_copies")));
            services.AddSingleton(filters);
            services.AddSingleton<ILoggerFactory>(_ =>
            {
                var factory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Debug));
                factory.AddProvider(_statements);
                return factory;
            });
        });

        using var scope = _newScope();
        var builder = new MigrationBuilder();
        builder.For<Bookcase>(shelf => shelf.EnsureCollection());
        builder.For<Author>(author => author.EnsureCollection());
        builder.For<Book>(book => book.EnsureCollection());
        builder.For<BookCopy>(copy => copy.EnsureCollection());
        await scope.ServiceProvider.GetRequiredService<IMigrationExecutor>().ApplyAsync(builder.Operations);
    }

    private async Task SeedAsync(QueryFilters filters)
    {
        await OpenAsync(filters);
        using var scope = _newScope();
        await AddAsync(scope, First, Second);
        await AddAsync(scope, Ana, Bia);
        await AddAsync(scope, Old, Middle, New, Secret, Lone);
        await AddAsync(scope,
            new BookCopy { BookId = Old.Id, Number = 1 },
            new BookCopy { BookId = Old.Id, Number = 2, DeletedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) },
            new BookCopy { BookId = Secret.Id, Number = 3 });
        _statements.Clear();
    }

    private static async Task AddAsync<TEntity>(IServiceScope scope, params TEntity[] entities) where TEntity : class, IEntity<Guid>
    {
        var repository = scope.ServiceProvider.GetRequiredService<IAsyncRepository<TEntity, Guid>>();
        foreach (var entity in entities)
        {
            await repository.AddAsync(entity);
        }

        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
    }

    private static QueryFilters HidingBooks => new QueryFilters().For<Book>(book => !book.Hidden);

    private static QueryOptions<Bookcase> Bookcases => new QueryOptions<Bookcase>().OrderBy(shelf => shelf.Name);

    private static QueryOptions<Book> Books => new QueryOptions<Book>().OrderBy(book => book.Year);

    private async Task<List<TEntity>> ReadAsync<TEntity>(QueryOptions<TEntity> options) where TEntity : class, IEntity<Guid> =>
        (await _newScope().ServiceProvider.GetRequiredService<IAsyncRepository<TEntity, Guid>>().GetAllAsync(options)).ToList();

    private static IEnumerable<string> Titles(Bookcase shelf) => shelf.Books.Select(book => book.Title);

    // ---------------------------------------------------------------- a collection

    [Test]
    public async Task A_collection_leaves_out_what_the_global_filter_hides()
    {
        await SeedAsync(HidingBooks);

        var shelves = await ReadAsync(Bookcases.Include(shelf => shelf.Books));

        Assert.That(Titles(shelves[0]), Is.EquivalentTo(new[] { "old", "middle", "new" }));
        Assert.That(shelves[1].Name, Is.EqualTo("second"), "a shelf whose every book is hidden is still read");
        Assert.That(shelves[1].Books, Is.Empty);
        Assert.That(_statements.On("books").Single(), Does.Contain("idden"), "the filter runs in the include's own statement");
    }

    [Test]
    public async Task A_collection_read_ignoring_the_filters_has_every_row()
    {
        await SeedAsync(HidingBooks);

        var shelves = await ReadAsync(Bookcases.Include(shelf => shelf.Books).IgnoringQueryFilters());

        Assert.That(Titles(shelves[0]), Is.EquivalentTo(new[] { "old", "middle", "new", "secret" }));
        Assert.That(Titles(shelves[1]), Is.EqualTo(new[] { "lone" }));
    }

    // ---------------------------------------------------------------- a shaped collection

    /// <summary>A customization is lowered into a read of its own, which must carry the read's word on the global filters.</summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task An_include_of_a_customized_read_is_filtered_unless_the_read_ignores_the_filters(bool inTheStore)
    {
        await SeedAsync(HidingBooks);
        Func<string, bool> known = name => name is "first" or "second";
        QueryOptions<Bookcase> Shelves() => new QueryOptions<Bookcase>().Include(shelf => shelf.Books).AllowClientEvaluation()
            .WithAfterCustomization(shelves => inTheStore
                ? shelves.OrderBy(shelf => shelf.Name).Take(2)
                : shelves.Where(shelf => known(shelf.Name)).OrderBy(shelf => shelf.Name).Take(2));

        var filtered = await ReadAsync(Shelves());
        var every = await ReadAsync(Shelves().IgnoringQueryFilters());

        Assert.That(Titles(filtered[0]), Is.EquivalentTo(new[] { "old", "middle", "new" }));
        Assert.That(filtered[1].Books, Is.Empty);
        Assert.That(Titles(every[0]), Is.EquivalentTo(new[] { "old", "middle", "new", "secret" }));
        Assert.That(Titles(every[1]), Is.EqualTo(new[] { "lone" }));
    }

    [Test]
    public async Task A_shape_counts_its_skip_and_limit_over_the_rows_the_filter_lets_through()
    {
        await SeedAsync(HidingBooks);

        var newest = await ReadAsync(Bookcases.Include(shelf => shelf.Books, books => books.OrderByDescending(book => book.Year).Take(2)));
        var next = await ReadAsync(Bookcases.Include(shelf => shelf.Books, books => books.OrderByDescending(book => book.Year).Skip(1).Take(1)));

        Assert.That(Titles(newest[0]), Is.EqualTo(new[] { "new", "middle" }), "the hidden book takes no place in the limit");
        Assert.That(newest[1].Books, Is.Empty);
        Assert.That(Titles(next[0]), Is.EqualTo(new[] { "middle" }), "nor in the skip");
    }

    [Test]
    public async Task A_shapes_own_filter_is_met_beside_the_global_one()
    {
        await SeedAsync(HidingBooks);

        var shaped = await ReadAsync(Bookcases.Include(shelf => shelf.Books,
            books => books.Where(book => book.Year > 2001 || book.Title == "old").Where(book => book.Year != 2002).OrderBy(book => book.Year)));

        Assert.That(Titles(shaped[0]), Is.EqualTo(new[] { "old", "new" }));
    }

    [Test]
    public async Task A_shaped_collection_read_ignoring_the_filters_has_every_row()
    {
        await SeedAsync(HidingBooks);

        var shelves = await ReadAsync(Bookcases.IgnoringQueryFilters()
            .Include(shelf => shelf.Books, books => books.OrderByDescending(book => book.Year).Take(2)));

        Assert.That(Titles(shelves[0]), Is.EqualTo(new[] { "secret", "new" }));
        Assert.That(Titles(shelves[1]), Is.EqualTo(new[] { "lone" }));
    }

    /// <summary>The order of a shape reads the row a member refers to as the read does: hidden, or not when the read ignores the filters.</summary>
    [Test]
    public async Task A_shapes_order_reads_the_referenced_rows_the_read_sees()
    {
        await SeedAsync(new QueryFilters().For<Author>(author => !author.Retired));
        QueryOptions<Bookcase> Shelves() => new QueryOptions<Bookcase>().OrderBy(shelf => shelf.Name)
            .Include(shelf => shelf.Books, books => books.OrderByDescending(book => book.Author!.Name ?? "a").ThenBy(book => book.Author!.Name.Length + book.Year).Take(2));

        var filtered = await ReadAsync(Shelves());
        var every = await ReadAsync(Shelves().IgnoringQueryFilters());

        Assert.That(Titles(filtered[0]), Is.EqualTo(new[] { "old", "new" }), "bia is retired: her book has no author to order by");
        Assert.That(Titles(every[0]), Is.EqualTo(new[] { "middle", "old" }), "a read of every row orders by her name");
    }

    // ---------------------------------------------------------------- a reference

    [Test]
    public async Task A_reference_to_a_hidden_row_stays_null_and_its_owner_is_read()
    {
        await SeedAsync(new QueryFilters().For<Author>(author => !author.Retired));

        var books = await ReadAsync(Books.Include(nameof(Book.Author)));
        var all = await ReadAsync(Books.Include(nameof(Book.Author)).IgnoringQueryFilters());

        Assert.That(books.Select(book => (book.Title, book.Author?.Name)), Is.EqualTo(new (string, string?)[]
        {
            ("old", "ana"), ("middle", null), ("new", "ana"), ("secret", "ana"), ("lone", null),
        }));
        Assert.That(books[1].AuthorId, Is.EqualTo(Bia.Id), "the key still says who it is");
        Assert.That(all.Select(book => book.Author?.Name), Is.EqualTo(new[] { "ana", "bia", "ana", "ana", "bia" }));
    }

    /// <summary>A projection that takes the entity whole reads an included navigation from what the include loaded.</summary>
    [Test]
    public async Task A_projection_of_the_whole_entity_takes_the_filtered_includes()
    {
        await SeedAsync(HidingBooks.For<Author>(author => !author.Retired));
        var shelves = _newScope().ServiceProvider.GetRequiredService<IAsyncRepository<Bookcase, Guid>>();
        var books = _newScope().ServiceProvider.GetRequiredService<IAsyncRepository<Book, Guid>>();

        var counted = (await shelves.GetMappedAsync(shelf => new { Shelf = shelf, Loaded = shelf.Books.Count },
            Bookcases.Include(shelf => shelf.Books))).ToList();
        var written = (await books.GetMappedAsync(book => new { Book = book, By = book.Author == null ? null : book.Author.Name },
            Books.Include(nameof(Book.Author)))).ToList();
        var all = (await shelves.GetMappedAsync(shelf => new { Shelf = shelf, Loaded = shelf.Books.Count },
            Bookcases.Include(shelf => shelf.Books).IgnoringQueryFilters())).ToList();

        Assert.That(counted.Select(row => (row.Shelf.Books.Count, row.Loaded)), Is.EqualTo(new[] { (3, 3), (0, 0) }));
        Assert.That(written.Select(row => (row.Book.Title, row.By)), Is.EqualTo(new (string, string?)[] { ("old", "ana"), ("middle", null), ("new", "ana") }));
        Assert.That(all.Select(row => (row.Shelf.Books.Count, row.Loaded)), Is.EqualTo(new[] { (4, 4), (1, 1) }));
    }

    // ---------------------------------------------------------------- a nested path

    [Test]
    public async Task A_nested_path_is_filtered_at_every_level()
    {
        await SeedAsync(HidingBooks.For<Author>(author => !author.Retired));

        var shelves = await ReadAsync(Bookcases.Include("Books.Author"));

        Assert.That(shelves[0].Books.OrderBy(book => book.Year).Select(book => (book.Title, book.Author?.Name)),
            Is.EqualTo(new (string, string?)[] { ("old", "ana"), ("middle", null), ("new", "ana") }));
        Assert.That(shelves[1].Books, Is.Empty);

        var all = await ReadAsync(Bookcases.Include("Books.Author").IgnoringQueryFilters());
        Assert.That(all[0].Books.OrderBy(book => book.Year).Select(book => (book.Title, book.Author?.Name)),
            Is.EqualTo(new (string, string?)[] { ("old", "ana"), ("middle", "bia"), ("new", "ana"), ("secret", "ana") }));
        Assert.That(all[1].Books.Select(book => (book.Title, book.Author?.Name)), Is.EqualTo(new (string, string?)[] { ("lone", "bia") }));
    }

    [Test]
    public async Task A_soft_deleted_row_stays_out_of_a_nested_collection()
    {
        await SeedAsync(new QueryFilters());

        var shelves = await ReadAsync(Bookcases.Include("Books.Copies"));
        var all = await ReadAsync(Bookcases.Include("Books.Copies").IgnoringQueryFilters());

        Assert.That(shelves[0].Books.Single(book => book.Title == "old").Copies.Select(copy => copy.Number), Is.EqualTo(new[] { 1 }));
        Assert.That(all[0].Books.Single(book => book.Title == "old").Copies.Select(copy => copy.Number), Is.EquivalentTo(new[] { 1, 2 }));
    }

    // ---------------------------------------------------------------- the filter's own shapes

    [Test]
    public async Task A_global_filter_that_crosses_a_relation_filters_an_include()
    {
        await SeedAsync(new QueryFilters().For<Book>(book => !book.Author!.Retired));

        var plain = await ReadAsync(Bookcases.Include(shelf => shelf.Books));
        var newest = await ReadAsync(Bookcases.Include(shelf => shelf.Books, books => books.OrderBy(book => book.Year).Skip(1).Take(1)));

        Assert.That(Titles(plain[0]), Is.EquivalentTo(new[] { "old", "new", "secret" }), "the retired author's book is hidden");
        Assert.That(plain[1].Books, Is.Empty);
        Assert.That(Titles(newest[0]), Is.EqualTo(new[] { "new" }));
    }

    [Test]
    public async Task A_filter_the_database_cannot_run_asks_for_client_evaluation()
    {
        await SeedAsync(new QueryFilters().For<Book>(book => IsShown(book)));

        var refused = Assert.CatchAsync<NotSupportedException>(() => ReadAsync(Bookcases.Include(shelf => shelf.Books)));
        Assert.That(refused!.Message, Does.Contain("Books").And.Contain("AllowClientEvaluation"), "never a book the filter would hide");

        var plain = await ReadAsync(Bookcases.Include(shelf => shelf.Books).AllowClientEvaluation());
        var newest = await ReadAsync(Bookcases.AllowClientEvaluation()
            .Include(shelf => shelf.Books, books => books.OrderByDescending(book => book.Year).Skip(1).Take(2)));

        Assert.That(Titles(plain[0]), Is.EquivalentTo(new[] { "old", "middle", "new" }));
        Assert.That(plain[1].Books, Is.Empty);
        Assert.That(Titles(newest[0]), Is.EqualTo(new[] { "middle", "old" }), "the skip and the limit count what the filter keeps");
    }

    private static bool IsShown(Book book) => !book.Hidden;

    /// <summary>
    ///     2,000 shelves and a filter that binds 150 values: together more than SQL Server takes in one statement, which the
    ///     include has to split the shelves' keys for.
    /// </summary>
    [Test]
    public async Task The_filters_values_count_towards_what_a_statement_binds()
    {
        var titles = Enumerable.Range(0, 150).Select(index => "title-" + index).ToList();
        await OpenAsync(new QueryFilters().For<Book>(book => titles.Contains(book.Title)));
        var many = Enumerable.Range(0, 2000).Select(index => new Bookcase { Name = "bookcase-" + index }).ToArray();
        using (var scope = _newScope())
        {
            await AddAsync(scope, many);
            await AddAsync(scope, many.SelectMany((shelf, index) => new[]
            {
                new Book { BookcaseId = shelf.Id, Title = titles[index % titles.Count], Year = 1 },
                new Book { BookcaseId = shelf.Id, Title = "other", Year = 2 },
            }).ToArray());
        }

        var plain = await ReadAsync(new QueryOptions<Bookcase>().Include(shelf => shelf.Books));
        var newest = await ReadAsync(new QueryOptions<Bookcase>()
            .Include(shelf => shelf.Books, books => books.Where(book => book.Year < 9).OrderByDescending(book => book.Year).Take(1)));

        Assert.That(plain, Has.Count.EqualTo(2000));
        Assert.That(plain.Select(shelf => shelf.Books.Single().Year), Is.All.EqualTo(1));
        Assert.That(newest.Select(shelf => shelf.Books.Single().Year), Is.All.EqualTo(1), "the newest the filter keeps");
    }

    /// <summary>The statements the engine ran.</summary>
    private sealed class Statements : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> _all = new();

        /// <summary>The reads of a table.</summary>
        public IReadOnlyList<string> On(string table) =>
            _all.Where(statement => statement.Contains("SELECT") && statement.Contains(table)).ToList();

        public void Clear() => _all.Clear();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id == 10001)
            {
                _all.Enqueue(formatter(state, exception));
            }
        }

        public void Dispose()
        {
        }
    }
}
