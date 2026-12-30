# Changelog

## [7.10.2](https://github.com/eQuantic/core-data/compare/v7.10.1...v7.10.2) (2026-12-30)

### Bug Fixes

* a float is found, computed and read with the digits C# has of it ([#69](https://github.com/eQuantic/core-data/issues/69)) ([4036ebc](https://github.com/eQuantic/core-data/commit/4036ebc9f77ef599ecd19838c179b9f1d9d5f6ae))
* a lost answer does not lose a lease, and a migration run that loses its lock stops ([#68](https://github.com/eQuantic/core-data/issues/68)) ([99e6a59](https://github.com/eQuantic/core-data/commit/99e6a59bc63a68ba68267b945a1c0b99221e3547))
* a MongoDB or Cosmos DB migration that was not recorded runs again ([#65](https://github.com/eQuantic/core-data/issues/65)) ([0190f7b](https://github.com/eQuantic/core-data/commit/0190f7b85db26dbd66dd2495c6449d42659cffae))
* **cosmos:** a member with a converter of its own is compared and updated as the document holds it ([#72](https://github.com/eQuantic/core-data/issues/72)) ([6d4d31c](https://github.com/eQuantic/core-data/commit/6d4d31cdfe1cd42e864daf4b7de97424891c911c))
* **mongodb:** a migration's steps and its record survive a failover together ([#71](https://github.com/eQuantic/core-data/issues/71)) ([3461695](https://github.com/eQuantic/core-data/commit/3461695ad6cfa08697e4b0c4c6e1f92cfa936873))
* **mongodb:** a transaction reads from the primary, wherever its client reads ([#70](https://github.com/eQuantic/core-data/issues/70)) ([74f3ea6](https://github.com/eQuantic/core-data/commit/74f3ea6214d46efb8fab4213dae3965a72cd24b9))
* **mongodb:** the reads that decide a write go to the primary ([#66](https://github.com/eQuantic/core-data/issues/66)) ([b6bacb3](https://github.com/eQuantic/core-data/commit/b6bacb37dd93e856bd09b6fd59d0f9d4563102fb))
* **relational:** a migration has a command timeout of its own, and runs again after it was cut ([#67](https://github.com/eQuantic/core-data/issues/67)) ([4dd82f5](https://github.com/eQuantic/core-data/commit/4dd82f530aad1757bded8853f452ead37df14b41))

## [7.10.1](https://github.com/eQuantic/core-data/compare/v7.10.0...v7.10.1) (2026-12-26)

### Bug Fixes

* **cassandra:** a migration outwaits a loaded cluster, and runs again after a lost answer ([#64](https://github.com/eQuantic/core-data/issues/64)) ([bdaebe7](https://github.com/eQuantic/core-data/commit/bdaebe7a1fce322700d7c665546c4c567516572b))

## [7.10.0](https://github.com/eQuantic/core-data/compare/v7.9.1...v7.10.0) (2026-12-26)

### Features

* **cosmosdb:** a filter computes in the store, with the answers C# gives ([#63](https://github.com/eQuantic/core-data/issues/63)) ([0811f18](https://github.com/eQuantic/core-data/commit/0811f18169ee94069a7cbc3efda2fd0f42532cfd))

## [7.9.1](https://github.com/eQuantic/core-data/compare/v7.9.0...v7.9.1) (2026-12-26)

### Bug Fixes

* a value beside a computed date is the one beside the column itself ([#62](https://github.com/eQuantic/core-data/issues/62)) ([7307f7a](https://github.com/eQuantic/core-data/commit/7307f7a1153de9b04a634120786d298e6f1c9067))

## [7.9.0](https://github.com/eQuantic/core-data/compare/v7.8.3...v7.9.0) (2026-12-26)

### Features

* **query:** a filter computes in the store, with the answers C# gives ([#61](https://github.com/eQuantic/core-data/issues/61)) ([e811c76](https://github.com/eQuantic/core-data/commit/e811c76188db6576a07647b605332375d72a4863))

## [7.8.3](https://github.com/eQuantic/core-data/compare/v7.8.2...v7.8.3) (2026-12-25)

### Bug Fixes

* **query:** a condition over a group keeps the groups C# keeps when a key or an aggregate is null ([#60](https://github.com/eQuantic/core-data/issues/60)) ([cc1f6ee](https://github.com/eQuantic/core-data/commit/cc1f6ee75b1f5ad6e2ca144db3a6ccc78a01ee8f))

## [7.8.2](https://github.com/eQuantic/core-data/compare/v7.8.1...v7.8.2) (2026-12-25)

### Bug Fixes

* **cosmos:** a filter reads a member that may be null through Value, HasValue and a default ([#59](https://github.com/eQuantic/core-data/issues/59)) ([a03dd83](https://github.com/eQuantic/core-data/commit/a03dd83849feba93669baf6a7067c94e9fdb09bf))

## [7.8.1](https://github.com/eQuantic/core-data/compare/v7.8.0...v7.8.1) (2026-12-25)

### Bug Fixes

* **query:** a negated filter keeps the rows whose member is null ([#58](https://github.com/eQuantic/core-data/issues/58)) ([cd26200](https://github.com/eQuantic/core-data/commit/cd2620043eb5b77c2e90b2e548fd6448c3a9c5cd))

## [7.8.0](https://github.com/eQuantic/core-data/compare/v7.7.2...v7.8.0) (2026-12-25)

### Features

* **query:** customizations run in the store on the relational engines and on Cassandra ([#55](https://github.com/eQuantic/core-data/issues/55)) ([b027d3a](https://github.com/eQuantic/core-data/commit/b027d3abe8e93244a31bde4919e1b975be9a0563)), closes [#9](https://github.com/eQuantic/core-data/issues/9)

## [7.7.2](https://github.com/eQuantic/core-data/compare/v7.7.1...v7.7.2) (2026-12-25)

### Bug Fixes

* an include loads only the related rows a global filter lets through ([#57](https://github.com/eQuantic/core-data/issues/57)) ([b88e028](https://github.com/eQuantic/core-data/commit/b88e028c1b7c3c1709c849b69f83dc9c36060cf7)), closes [#56](https://github.com/eQuantic/core-data/issues/56)

## [7.7.1](https://github.com/eQuantic/core-data/compare/v7.7.0...v7.7.1) (2026-12-25)

### Bug Fixes

* a sort and a projection read a referenced entity's members from its own row ([#54](https://github.com/eQuantic/core-data/issues/54)) ([c2dd4b2](https://github.com/eQuantic/core-data/commit/c2dd4b21c9a2f52b4d9fdf0365c8c54f86a25f8c)), closes [#53](https://github.com/eQuantic/core-data/issues/53)

## [7.7.0](https://github.com/eQuantic/core-data/compare/v7.6.0...v7.7.0) (2026-12-22)

### Features

* filters with optional parts, and a model that means the same on every relational engine ([#50](https://github.com/eQuantic/core-data/issues/50)) ([d6547cb](https://github.com/eQuantic/core-data/commit/d6547cbc42bed80bcd6ab976f290dca754456625)), closes [#42](https://github.com/eQuantic/core-data/issues/42) [#43](https://github.com/eQuantic/core-data/issues/43) [#44](https://github.com/eQuantic/core-data/issues/44) [#45](https://github.com/eQuantic/core-data/issues/45) [#46](https://github.com/eQuantic/core-data/issues/46) [#47](https://github.com/eQuantic/core-data/issues/47) [#48](https://github.com/eQuantic/core-data/issues/48) [#49](https://github.com/eQuantic/core-data/issues/49)

## [7.6.0](https://github.com/eQuantic/core-data/compare/v7.5.0...v7.6.0) (2026-12-22)

### Features

* lists of scalars on every relational engine, and commits that keep their versions and free a unique value before taking it ([#41](https://github.com/eQuantic/core-data/issues/41)) ([1d7f49d](https://github.com/eQuantic/core-data/commit/1d7f49d9bec1e0640955587a9a251f8c7bbaf46b)), closes [#25](https://github.com/eQuantic/core-data/issues/25) [#38](https://github.com/eQuantic/core-data/issues/38) [#39](https://github.com/eQuantic/core-data/issues/39) [#40](https://github.com/eQuantic/core-data/issues/40)

## [7.5.0](https://github.com/eQuantic/core-data/compare/v7.4.0...v7.5.0) (2026-12-15)

### Features

* foreign keys, checks and composite index options in the model, evolution steps on newer schemas, and locked document runners ([#37](https://github.com/eQuantic/core-data/issues/37)) ([306131a](https://github.com/eQuantic/core-data/commit/306131a5d801c8e379d236775be042128c1513fa))

## [7.4.0](https://github.com/eQuantic/core-data/compare/v7.3.0...v7.4.0) (2026-12-15)

### Features

* JSON text members, row claims, safe migration runs and a relational health check ([#31](https://github.com/eQuantic/core-data/issues/31)) ([647c77e](https://github.com/eQuantic/core-data/commit/647c77ebd436dab30ea2458a967bfd5112ed10ce))

## [7.3.0](https://github.com/eQuantic/core-data/compare/v7.2.1...v7.3.0) (2026-12-15)

### Features

* a relational database's model composes from every module's contribution ([#30](https://github.com/eQuantic/core-data/issues/30)) ([ed25988](https://github.com/eQuantic/core-data/commit/ed25988212697907bb2dee65edbf1aaea113d7cd))

## [7.2.1](https://github.com/eQuantic/core-data/compare/v7.2.0...v7.2.1) (2026-12-15)

### Bug Fixes

* a DateTimeOffset member is written and read as its instant on PostgreSQL and MySQL ([#29](https://github.com/eQuantic/core-data/issues/29)) ([25599bb](https://github.com/eQuantic/core-data/commit/25599bbab287fe719ad133b5dfd87fc478b65e03))

## [7.2.0](https://github.com/eQuantic/core-data/compare/v7.1.1...v7.2.0) (2026-12-08)

### Features

* a label an enum does not declare reads as the member marked [UnknownLabel] ([#20](https://github.com/eQuantic/core-data/issues/20)) ([463a9fb](https://github.com/eQuantic/core-data/commit/463a9fbca238fb4df0185415cc2f52a820c7bb96)), closes [#19](https://github.com/eQuantic/core-data/issues/19)

## [7.1.1](https://github.com/eQuantic/core-data/compare/v7.1.0...v7.1.1) (2026-11-18)

### Bug Fixes

* a stored null reads as null, not as the member's initializer ([#18](https://github.com/eQuantic/core-data/issues/18)) ([b9c4d6c](https://github.com/eQuantic/core-data/commit/b9c4d6c20a2051ec441852d57306121ceca2aca5)), closes [#16](https://github.com/eQuantic/core-data/issues/16)

## [7.1.0](https://github.com/eQuantic/core-data/compare/v7.0.0...v7.1.0) (2026-11-15)

### Features

* map a schema another tool created, with every driver at its latest ([#15](https://github.com/eQuantic/core-data/issues/15)) ([86b2854](https://github.com/eQuantic/core-data/commit/86b2854e7d0a6ffdbc75aebe20275f66110aa806)), closes [#14](https://github.com/eQuantic/core-data/issues/14)

## [7.0.0](https://github.com/eQuantic/core-data/compare/v6.9.0...v7.0.0) (2026-11-14)

### ⚠ BREAKING CHANGES

* a taken key is `DuplicateKeyException` on every write path, MongoDB `UpdateManyAsync` returns the matched count, MongoDB and Cosmos DB `DeleteManyAsync` honour soft delete, a MySQL bulk load with a taken key fails as a whole, Cosmos DB ETag refusals are `ConcurrencyConflictException`, a MongoDB counter no longer rolls back with a transaction, and a Cassandra include or relation read with no partition needs `.AllowFiltering()`.

### Features

* the persistence eQuantic Space needs, on every engine ([#13](https://github.com/eQuantic/core-data/issues/13)) ([aa5830c](https://github.com/eQuantic/core-data/commit/aa5830c2e7078cd2e0d7d0eb8d5110c1d94c07e1)), closes [#12](https://github.com/eQuantic/core-data/issues/12)

## [6.9.0](https://github.com/eQuantic/core-data/compare/v6.8.0...v6.9.0) (2026-07-27)

### Features

* **evolution:** the drift comparison moves to the contracts ([f3be7c3](https://github.com/eQuantic/core-data/commit/f3be7c326abe0329613c66b7d32119b875f7cc46))

## [6.8.0](https://github.com/eQuantic/core-data/compare/v6.7.0...v6.8.0) (2026-07-26)

### Features

* **evolution:** a startup project, MongoDB index drift, one check per container ([52bc4ca](https://github.com/eQuantic/core-data/commit/52bc4cae638ccd4fa4d9edb70069a84ff25a4983))
* **migrations:** resize, rename and drop a whole collection ([0054cdf](https://github.com/eQuantic/core-data/commit/0054cdfac8715d7cdba212fd4c927c107b5770a5)), closes [#error](https://github.com/eQuantic/core-data/issues/error) [#error](https://github.com/eQuantic/core-data/issues/error)

## [6.7.0](https://github.com/eQuantic/core-data/compare/v6.6.0...v6.7.0) (2026-07-26)

### Features

* **evolution:** the tooling reaches all six stores ([84fea9d](https://github.com/eQuantic/core-data/commit/84fea9d9fe25063b7a683a086097b8154370826f))

## [6.6.0](https://github.com/eQuantic/core-data/compare/v6.5.0...v6.6.0) (2026-07-26)

### Features

* **evolution:** snapshot-driven migrations and drift checking ([8b1115c](https://github.com/eQuantic/core-data/commit/8b1115c033c4ef48ad69befb1dd95c61f8edf472)), closes [#error](https://github.com/eQuantic/core-data/issues/error)

## [6.5.0](https://github.com/eQuantic/core-data/compare/v6.4.0...v6.5.0) (2026-07-24)

### Features

* **datamodel:** bring the data model into this repository ([db04672](https://github.com/eQuantic/core-data/commit/db046723742aeea0f8f34b416e735a594d35797a))

## [6.4.0](https://github.com/eQuantic/core-data/compare/v6.3.0...v6.4.0) (2026-07-24)

### Features

* **aot:** NativeAOT-friendly registration + operator rooting — the stack runs as a native binary ([7c4b205](https://github.com/eQuantic/core-data/commit/7c4b20527e377fe4b06da541637364cc4feaa31e))
* **migrations:** explicit registration — the last NativeAOT wall closes ([44f50d0](https://github.com/eQuantic/core-data/commit/44f50d0f48d83636122d0a2de633e5122bc51fec))
* **relational:** native bulk load + typed raw SQL — the two escape hatches, honest about their cost ([fd4b9ac](https://github.com/eQuantic/core-data/commit/fd4b9ac394237f65cf3bf5c10b9499d2cd4dcdc6))

## [6.3.0](https://github.com/eQuantic/core-data/compare/v6.2.0...v6.3.0) (2026-07-23)

### Features

* **observability:** first-class logging and metrics — EF-style categories, no per-logger packages ([7faaba2](https://github.com/eQuantic/core-data/commit/7faaba22ef7a37419010d53d5b11eedca92c639f))

## [6.2.0](https://github.com/eQuantic/core-data/compare/v6.1.0...v6.2.0) (2026-07-23)

### Features

* **analyzers:** compile-time model diagnostics (EQD001-EQD011), shipped inside the core package ([8cbe815](https://github.com/eQuantic/core-data/commit/8cbe815233f3cab02fb88f130bff5ad18c2bf1fd))
* **generators:** source-generated entity accessors — reflection out of the hot paths ([dda62c7](https://github.com/eQuantic/core-data/commit/dda62c7952d698efb81b35d5b2942d22260cf030))

### Performance Improvements

* **benchmarks:** comparative suite vs EF Core, Dapper and raw Npgsql — with published numbers ([2590602](https://github.com/eQuantic/core-data/commit/2590602dbb9a466e5e1bc625456a3d0a0a5f5a6a))
* **relational:** reader-direct projections and one-statement commits — the two published weak spots, erased ([6edb1fe](https://github.com/eQuantic/core-data/commit/6edb1fe45583b4414e9b5e24ac109bae970600ec))
* **relational:** structural projector cache — mapped reads tie the raw-driver floor ([fe2c099](https://github.com/eQuantic/core-data/commit/fe2c099c0031d9f82f2b9cdcd34a799f723a6cf0))

## [6.1.0](https://github.com/eQuantic/core-data/compare/v6.0.0...v6.1.0) (2026-07-22)

### Features

* **modeling:** close the annotation asymmetries across providers ([095ed4c](https://github.com/eQuantic/core-data/commit/095ed4ce2f9ae164515c4f6a80fb7d0d7bd9c7b0))
* **modeling:** hierarchical partition keys, portable ClusteringKey, composite keys and facets ([01f1790](https://github.com/eQuantic/core-data/commit/01f1790e142559727a6f603e977335eb28b715b0))
* **modeling:** optimistic concurrency, native TTL and search indexes reach every store that has them ([067d1d8](https://github.com/eQuantic/core-data/commit/067d1d85642b94ec6a59dbecc07e5984e83e94c4))
* **modeling:** serializer-backed mappings on Cosmos DB and a fluent MongoDB model ([ea4884a](https://github.com/eQuantic/core-data/commit/ea4884ac9c58c009215885a504050621a4236ab2))

## [6.0.0](https://github.com/eQuantic/core-data/compare/v5.8.0...v6.0.0) (2026-07-22)

### ⚠ BREAKING CHANGES

* **core:** requires eQuantic.Core.DataModel 4.0.0 and
eQuantic.Core.Domain 4.0.0. Must be released AFTER core-api publishes the
4.0.0 packages (this branch builds against them; it is held for that ordering,
not pushed). Validated locally against a 4.0.0 pack of DataModel/Domain: full
solution builds, core unit tests 62/62, PostgreSQL suite 48/48 including the
DataModel EntityHistoryDataBase compatibility test.

### Features

* **core:** source IEntity from eQuantic.Core.DataModel (dependency inverted) ([8406b76](https://github.com/eQuantic/core-data/commit/8406b7619aabbaf2b0ac426e106f0659afdf6a55))

## [5.8.0](https://github.com/eQuantic/core-data/compare/v5.7.0...v5.8.0) (2026-07-22)

### Features

* **core,relational,mongodb,cassandra,cosmosdb:** live-schema evolution and rich index options in the fluent migrations ([abc00f1](https://github.com/eQuantic/core-data/commit/abc00f1ee1f5cffa950e35cd5d72b479cd85cea5))
* **core,relational,mongodb,cosmosdb,cassandra:** entity lifecycle by convention and relational optimistic concurrency ([2f6f3f7](https://github.com/eQuantic/core-data/commit/2f6f3f7a078e25604633863c522fca25dfceba51))
* **core,relational,mongodb,cosmosdb,cassandra:** store-neutral modeling annotations with explicit precedence and a model Explain ([c7d7ffe](https://github.com/eQuantic/core-data/commit/c7d7ffeb2df41cb2b39d484ec4d9f6b91ffc9b59))
* **core:** DataConventions — tunable lifecycle conventions with who-stamps for eQuantic.Core.DataModel shapes ([f47922c](https://github.com/eQuantic/core-data/commit/f47922cfd8458e6c297f48eaa2c3f345c5f49429))
* **postgresql,mysql,cassandra,cosmosdb:** jsonb documents, MariaDB dialect, SASI LIKE pushdown and Cosmos GroupBy ([226484d](https://github.com/eQuantic/core-data/commit/226484d0104bf8c4b5e0117d5aa6d6a09151e2cf))
* **relational:** declared navigations with nested includes, and opt-in transient-fault retries ([820bae5](https://github.com/eQuantic/core-data/commit/820bae5a66277db4930e55bfde85ed24fe3fa159))
* **relational:** value converters — Value Objects and enums-as-strings mapped to stored scalars ([8dd1a35](https://github.com/eQuantic/core-data/commit/8dd1a35cb2f8909ca3c8fbe3800a707424a355a4))

### Bug Fixes

* **cosmosdb:** reject GroupBy honestly instead of emitting invalid SQL ([d46ecea](https://github.com/eQuantic/core-data/commit/d46ecea253edea797049de385e65dd83452abb60))

## [5.7.0](https://github.com/eQuantic/core-data/compare/v5.6.1...v5.7.0) (2026-07-22)

### Features

* **core,relational,cassandra:** complex-query surface — LIKE pushdown, Min/Max/Avg, relational Include and FromSql ([1ed14f9](https://github.com/eQuantic/core-data/commit/1ed14f9daafac8ececb9e74ce3c92f72aae28a93))
* **core,relational:** extensible database functions — Db markers, FunctionFilter and the dialect registry ([e269dc9](https://github.com/eQuantic/core-data/commit/e269dc951b3b0422a8173cccc8c9793d7d20106b))
* **core,relational:** typed GroupBy with server-side aggregate projection ([6ef627c](https://github.com/eQuantic/core-data/commit/6ef627ceb1cff50bf29ce7fb862bea16ed8cc3d6))
* **core,relational:** typed UNION/UNION ALL across entities and HAVING for grouped reads ([8d57354](https://github.com/eQuantic/core-data/commit/8d57354d097feb6985e6cb83b4c31696a24a167f))
* **mongodb,cassandra,cosmosdb:** grouped, union and aggregate reads across the document and wide-column providers ([a7d14a3](https://github.com/eQuantic/core-data/commit/a7d14a3c5c6ed0d7e0bcc9016054d0fc4af3b681))
* **mysql,sqlserver:** native MySQL and SQL Server providers as dialects ([6439b63](https://github.com/eQuantic/core-data/commit/6439b63be2627f54e7e7dd798cfb112949ddfe35))
* **postgresql:** native PostgreSQL provider over a shared relational engine ([c322a64](https://github.com/eQuantic/core-data/commit/c322a64a3c500f913cb34967ca0ea2b83692b7b4))

## [5.6.1](https://github.com/eQuantic/core-data/compare/v5.6.0...v5.6.1) (2026-07-21)

### Performance Improvements

* **core:** evaluate one-shot parameter-free folds by interpretation ([5e74d6a](https://github.com/eQuantic/core-data/commit/5e74d6aa9b4462639531b9dc4182d92b565cac3f))

## [5.6.0](https://github.com/eQuantic/core-data/compare/v5.5.0...v5.6.0) (2026-07-21)

### Features

* **cassandra:** counter columns and IF NOT EXISTS lightweight transactions ([f456c5e](https://github.com/eQuantic/core-data/commit/f456c5e72761f436546f6614c2e40ce715458087))
* **cassandra:** OR-split — partition-pinned OR branches run as parallel native queries ([e705fd6](https://github.com/eQuantic/core-data/commit/e705fd610b02657a7fef7507af11882aa441dc07))
* **core,cassandra,cosmosdb:** continuation-token paging over the native paths ([7b51e20](https://github.com/eQuantic/core-data/commit/7b51e208474b0da9c74a3595ba92ffef68b212d0))
* **core,providers:** global query filters, OpenTelemetry activities, per-operation consistency/TTL ([e99509a](https://github.com/eQuantic/core-data/commit/e99509aa0e0fa65fa630d221bb2710341bddd71d))
* **core,providers:** pushdown+residual engine, Explain, prepared statements ([8541a0b](https://github.com/eQuantic/core-data/commit/8541a0b6916eb04d5777f372ef006e40d337bca1))
* **core:** evaluate parameter-free filter operands at translation time ([1d09d11](https://github.com/eQuantic/core-data/commit/1d09d11600dfb76a4c7ef96a77b0cbdc7bff9286))
* **cosmosdb:** optimistic concurrency through the document ETag ([5555dfd](https://github.com/eQuantic/core-data/commit/5555dfd61c6b71cf0cbe2abd2f74af465aa6bda5))
* **mongodb:** reads join the active transaction session ([cde1957](https://github.com/eQuantic/core-data/commit/cde19576d5f0d29ae65162b48a71365f0302862c))
* **providers:** computed set-based updates via a shared update IR ([6b59be1](https://github.com/eQuantic/core-data/commit/6b59be1eeb35b9e5a155cbaec3f0d5e190094ca3))
* **providers:** IAsyncEnumerable streaming + MongoDB keyset continuation paging ([39faf6b](https://github.com/eQuantic/core-data/commit/39faf6b2f11dba6e41c8d09c1824d0de454cca98))

## [5.5.0](https://github.com/eQuantic/core-data/compare/v5.4.0...v5.5.0) (2026-07-21)

### Features

* **mongodb:** Include navigations via server-side $lookup ([455fef2](https://github.com/eQuantic/core-data/commit/455fef268bdbe1d7be07789b1a61ed2fbb39fb3b))

## [5.4.0](https://github.com/eQuantic/core-data/compare/v5.3.0...v5.4.0) (2026-07-21)

### Features

* **cassandra:** full provider on the reusable translator + CQL renderer ([58e2775](https://github.com/eQuantic/core-data/commit/58e2775db884852cb8bf0871d65537cfb91e9d26))
* **cassandra:** scaffold + table/key model + hybrid CQL filter translator ([da33ab0](https://github.com/eQuantic/core-data/commit/da33ab0ee61d9a4697053614b7a656dbcdc0e98c))
* **core:** reusable query-filter translation (IR + interpreter) ([b536831](https://github.com/eQuantic/core-data/commit/b536831a18a09733393fb5413ff544d7ce300061))

### Bug Fixes

* **cassandra:** materialize rows by Cassandra's lower-cased column names ([4905ade](https://github.com/eQuantic/core-data/commit/4905ade45d64fc4f0cad080b94b1947ca7926cd1))
* **cassandra:** migration history table cannot lead with an underscore ([500bc98](https://github.com/eQuantic/core-data/commit/500bc98c28c46dfbd4fcb8102bb60f7407e4eecb))

## [5.3.0](https://github.com/eQuantic/core-data/compare/v5.2.0...v5.3.0) (2026-07-20)

### Features

* **cosmosdb:** lean write model (UnitOfWork, Set) + $set→patch ([0205931](https://github.com/eQuantic/core-data/commit/02059311caa9d64eb55089287af1fc9e35dd44ce))
* **cosmosdb:** migration engine + DI ([3f2bd99](https://github.com/eQuantic/core-data/commit/3f2bd99d83325b6afa9ee45d8839035cb185562e))
* **cosmosdb:** partition-key inference + ToSelector via eQuantic.Linq.Expressions ([0073468](https://github.com/eQuantic/core-data/commit/007346836d1fdd45a0c431f523fd8434886fd69c))
* **cosmosdb:** repository read/write surface + query shaping ([7fb44f8](https://github.com/eQuantic/core-data/commit/7fb44f8664489b030778f1c25ed328d284d5dc9f))
* **cosmosdb:** scaffold the native provider + partition-key model ([8bc9431](https://github.com/eQuantic/core-data/commit/8bc9431b775aa1404e4160552a7c3cc674a5f0ec))

### Performance Improvements

* **cosmosdb:** server-side Sum via the SDK LINQ aggregate ([03dcc5b](https://github.com/eQuantic/core-data/commit/03dcc5bed8886afce484a3a4cd8a5cf277cdb550))

## [5.2.0](https://github.com/eQuantic/core-data/compare/v5.1.0...v5.2.0) (2026-07-20)

### Features

* fluent, typed migration authoring contracts ([b7da1d6](https://github.com/eQuantic/core-data/commit/b7da1d6da1d10b04c2d3918dd8e9306216229c1f))
* **migration:** add first-class migration abstractions to the contracts ([b602e66](https://github.com/eQuantic/core-data/commit/b602e663f60304b3ffbab75e72f7fc72fd4f25dc))
* MongoDB DI extensions + real-Mongo integration tests ([11157ea](https://github.com/eQuantic/core-data/commit/11157ea1f87d6483f22cb3cd466e4d7a62e11e69))
* MongoDB migration engine (executor, runner, history) ([2db1e33](https://github.com/eQuantic/core-data/commit/2db1e33ec9d76a89cebccb07383cba7034dd344a))
* **mongodb:** lean write model (staged writes + BulkWrite commit) + MongoSet ([6f05ca6](https://github.com/eQuantic/core-data/commit/6f05ca66046f18d6938571b5c0ad0628f575dd83))
* **mongodb:** scaffold the native provider + QueryOptions→IQueryable translator ([c8282b0](https://github.com/eQuantic/core-data/commit/c8282b0b98a4ad40aadaf1a40672063c7924f96d))
* native MongoDB repository read/write surface ([9f89d3c](https://github.com/eQuantic/core-data/commit/9f89d3c3b3c91bd896cf0755719bbbd49dc2e829))

## [5.1.0](https://github.com/eQuantic/core-data/compare/v5.0.0...v5.1.0) (2026-07-19)

### Features

* fluent typed filtering and ordering on QueryOptions ([e5bfb09](https://github.com/eQuantic/core-data/commit/e5bfb09207a0a7f7b5282cf8cc5be8ca1f9f16f7))
