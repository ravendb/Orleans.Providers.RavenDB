# RavenDB-Orleans Provider

[![Build](https://github.com/ravendb/Orleans.Providers.RavenDB/actions/workflows/orleansTests.yml/badge.svg)](https://github.com/ravendb/Orleans.Providers.RavenDB/actions/workflows/orleansTests.yml)
[![NuGet](https://img.shields.io/nuget/v/Orleans.Providers.RavenDB.svg)](https://www.nuget.org/packages/Orleans.Providers.RavenDB/)
[![License](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE.md)

## 📌 Overview

**RavenDB-Orleans Provider** is a [Microsoft Orleans](https://dotnet.github.io/orleans/) storage provider that integrates [RavenDB](https://ravendb.net/) as a backing store for grain persistence, reminders, clustering, the grain directory, and transactions.

This provider enables **high-performance, distributed applications** that leverage the event-driven, distributed actor model of Orleans with the **scalability and flexibility of RavenDB**.

---

## 🚀 Features
✔ **Grain Storage** – Persist and retrieve Orleans grain states using RavenDB.  
✔ **Reminders Provider** – Stores Orleans timers and reminders in RavenDB.  
✔ **Clustering Support** – Uses RavenDB for **Orleans cluster membership management**.  
✔ **Grain Directory** – Tracks which silo runs each grain, using RavenDB compare-exchange values.  
✔ **Transactions** – Stores Orleans transactional state, with cluster-wide RavenDB transactions by default.  
✔ **Optimized Queries** – Efficient indexing and querying using **RavenDB’s built-in indexing**.  
✔ **Fully Asynchronous** – Non-blocking, highly scalable storage provider.  
✔ **Orleans 10 on .NET 8 and later** – Built for Orleans 10.4.2; the package targets .NET 8 and runs on .NET 8 and .NET 10.  

---

## 🔧 Configuration

```csharp

var host = Host.CreateDefaultBuilder(args)
	.UseOrleans(siloBuilder =>
	{
		// Define RavenDB connection settings
		string serverUrl = "http://localhost:8080";
		string databaseName = "OrleansDemo";

		siloBuilder
			// Configure clustering with RavenDB
			.UseRavenDbMembershipTable(options =>
			{
				options.Urls = new[] { serverUrl };
				options.DatabaseName = databaseName;
			})
			// Configure grain storage with RavenDB
			.AddRavenDbGrainStorage("RavenGrainStorage", options =>
			{
				options.Urls = new[] { serverUrl };
				options.DatabaseName = databaseName;
			})
			// Configure reminders with RavenDB
			.AddRavenDbReminderTable(options =>
			{
				options.Urls = new[] { serverUrl };
				options.DatabaseName = databaseName;
			})
			// Configure other Orleans settings
			.Configure<ClusterOptions>(options =>
			{
				options.ClusterId = "dev";
				options.ServiceId = "OrleansDemo";
			})
			.Configure<EndpointOptions>(options =>
			{
				options.AdvertisedIPAddress = IPAddress.Loopback;
				options.SiloPort = 11111;
				options.GatewayPort = 30000;
			})
			.ConfigureLogging(logging => logging.AddConsole());
	}).Build();

await host.RunAsync();
```

A client finds the gateways through the same membership data:

```csharp
var client = Host.CreateDefaultBuilder(args)
	.UseOrleansClient(clientBuilder =>
	{
		clientBuilder
			// Silos accept only clients of their own cluster
			.Configure<ClusterOptions>(options =>
			{
				options.ClusterId = "dev";
				options.ServiceId = "OrleansDemo";
			})
			// Find that cluster's gateways in RavenDB
			.UseRavenDbClustering(options =>
			{
				options.Urls = new[] { "http://localhost:8080" };
				options.DatabaseName = "OrleansDemo";
				options.ClusterId = "dev";
			});
	}).Build();
```

### Grain directory

The grain directory records which silo runs each grain activation. Use it for all grain types:

```csharp
siloBuilder.UseRavenDbGrainDirectoryAsDefault(options =>
{
	options.Urls = new[] { "http://localhost:8080" };
	options.DatabaseName = "OrleansDemo";
});
```

or register it under a name and opt in per grain type:

```csharp
siloBuilder.AddRavenDbGrainDirectory("ravendb", options =>
{
	options.Urls = new[] { "http://localhost:8080" };
	options.DatabaseName = "OrleansDemo";
});

[GrainDirectory("ravendb")]
public class PaymentGrain : Grain, IPaymentGrain
{
}
```

Grain types without the attribute keep Orleans' default directory, unless one is registered with
`UseRavenDbGrainDirectoryAsDefault`.

Each active grain is one compare-exchange value, with the key `{ClusterId}/directory/{grain ID}`.
Compare-exchange keys are case-insensitive and limited to 512 bytes: don't use grain IDs that differ only by case, and
keep the cluster ID and grain keys short.
Compare-exchange writes go through the RavenDB cluster's consensus, so on a multi-node database two silos can't both
register the same grain. When a silo stops without cleaning up and membership declares it dead, Orleans replaces or
removes each of its entries the next time that grain is called. Entries have no expiry: the entry of a grain that is
never called again stays in the database.

### Transactions

Transactional state (`ITransactionalState<T>`, Orleans' ACID transactions across grains) can be stored in RavenDB.
Enable transactions on the silos and the clients, and register the storage:

```csharp
siloBuilder
	.UseTransactions()
	.AddRavenDbTransactionalStateStorageAsDefault(options =>
	{
		options.Urls = new[] { "http://localhost:8080" };
		options.DatabaseName = "OrleansDemo";
	});

clientBuilder.UseTransactions();
```

`AddRavenDbTransactionalStateStorage("name", ...)` registers it under a name, for states declared with
`[TransactionalState("state", "name")]`.

Each grain's state is one document in the `TransactionalStates` collection, with the ID
`TransactionalStates/{ServiceId}/{grain ID}/{state name}`: the committed state, the prepared states that are not
committed yet, and Orleans' transaction metadata. Every store saves that document in one RavenDB transaction.
The states are written with Orleans' JSON converters, not the document store's conventions, so grain IDs and grain
references inside a state are kept, whatever document store is used.
Document IDs are case-insensitive and limited to 512 bytes: don't use grain keys, state names or service IDs that differ
only by case (they would share one state), and keep them short.

**Cluster-wide transactions are the default** (unlike grain storage, where they are opt-in). On a database with more
than one node, two nodes can each accept a conflicting write; when they replicate, one of the writes is lost, even
after Orleans reported its transaction as committed. A cluster-wide transaction is accepted by the RavenDB cluster's
consensus, so only one of the writes succeeds. A grain that loads its state also waits until its node has every store
committed so far, so it does not start from an old copy. This costs an extra consensus step per store and per load.

Both need a majority of the cluster's nodes. If a node loses its connection to the others, the first request sent through
it can hang until it is back; later requests time out after about 15 seconds and move to another node.

Set `UseClusterWideTransactions = false` only when the database is on a single node (replication factor 1) and will
stay there: single-node transactions are faster and safe there. Switching an existing database between the two modes
is not supported.

### Notes

- A silo uses Orleans' `ClusterOptions.ClusterId` unless `ClusterId` is set on the provider's options; a client must set it in both `ClusterOptions` and `UseRavenDbClustering`.
- When several services share one database, set the same `ServiceId` on their silos and clients.
- A grain write or clear with a stale ETag throws `InconsistentStateException`.
- Membership doesn't support sharded databases.
- When upgrading from 1.0.x, stop all old silos before starting 10.4.2 silos: the two versions record silo heartbeats differently.

---

## 📦 Installation

You can install the package via NuGet:

```sh
dotnet add package Orleans.Providers.RavenDb
```

To build the project locally, run:
```sh
pwsh ./build.ps1
```
or (on Linux/macOS)
```sh
./build.sh
```
---

## 📖 Documentation Links
- Official Orleans Documentation: https://dotnet.github.io/orleans/
- RavenDB Documentation: https://ravendb.net/docs/
