using UnitTests.Grains;
using UnitTests.Infrastructure;
using Xunit;
using Orleans.Runtime;
using Orleans.Storage;

namespace UnitTests
{
    public class BasicStorageTests : IClassFixture<RavenDbStorageFixture>
    {
        private readonly RavenDbStorageFixture _fixture;

        public BasicStorageTests(RavenDbStorageFixture fixture)
        {
            _fixture = fixture;
        }

        [Fact]
        public async Task GrainStorage_ShouldHandleLargeState()
        {
            var grain = _fixture.Client.GetGrain<ILargeStateOrderGrain>(Guid.NewGuid());

            // Create a large state
            var largeOrderItems = Enumerable.Range(0, 10_000)
                .Select(i => new Product { Name = $"Product {i}", Price = i }).ToList();

            foreach (var item in largeOrderItems)
            {
                await grain.AddItem(item);
            }

            var items = await grain.GetOrderItems();
            Assert.Equal(10_000, items.Count);
        }

        [Fact]
        public async Task GrainStorage_ShouldHandleConcurrentWrites()
        {
            var grainIds = Enumerable.Range(1, 100).Select(id => _fixture.Client.GetGrain<ICounterGrain>(id)).ToList();

            var tasks = grainIds.Select(async grain =>
            {
                await grain.Increment();
                return await grain.GetCount();
            });

            var results = await Task.WhenAll(tasks);

            foreach (var result in results)
            {
                Assert.Equal(1, result); // Ensure each grain updated independently
            }
        }

        [Fact]
        public async Task GrainStorage_ShouldPersistStateAcrossDeactivation()
        {
            var grain = _fixture.Client.GetGrain<IPlayerGrain>(1);
            await grain.SetPlayerName("Test Player");
            await grain.Win();

            // Force grain deactivation
            await grain.ForceDeactivate();

            // Wait briefly to allow deactivation
            await Task.Delay(TimeSpan.FromSeconds(2));

            // Reactivate grain
            var reactivatedGrain = _fixture.Client.GetGrain<IPlayerGrain>(1);
            var name = await reactivatedGrain.GetPlayerName();
            var score = await reactivatedGrain.GetPlayerScore();

            Assert.Equal("Test Player", name);
            Assert.Equal(1, score);
        }

        [Fact]
        public async Task GrainStorage_ShouldHandleInvalidETag()
        {
            var grainId = Guid.NewGuid();
            var grain = _fixture.Client.GetGrain<IOrderGrain>(grainId);

            await grain.AddItem(new Product { Name = "Test Product", Price = 100 });
            
            // Simulate external modification between read & write
            await grain.OnBeforeWriteStateAsync(script: "this.TotalPrice += 5");

            // Attempt to modify the grain state 
            var exception = await Assert.ThrowsAsync<InconsistentStateException>(async () =>
            {
                await grain.AddItem(new Product { Name = "Product2", Price = 15 });
            });

            Assert.Contains("Optimistic concurrency violation", exception.Message);
        }

        [Fact]
        public async Task GrainStorage_ConcurrencyViolation_PreservesCauseAsInnerException()
        {
            var grain = _fixture.Client.GetGrain<IOrderGrain>(Guid.NewGuid());

            await grain.AddItem(new Product { Name = "Test Product", Price = 100 });

            // Simulate external modification between read & write
            await grain.OnBeforeWriteStateAsync(script: "this.TotalPrice += 5");

            var exception = await Assert.ThrowsAsync<InconsistentStateException>(async () =>
            {
                await grain.AddItem(new Product { Name = "Product2", Price = 15 });
            });

            // Distinguishing a write conflict, which is worth retrying, from any other storage
            // failure means inspecting the cause. Message text is not a stable thing to branch on.
            Assert.NotNull(exception.InnerException);
            Assert.Contains("ConcurrencyException", exception.InnerException!.Message);
        }

        [Fact]
        public async Task GrainStorage_ShouldHandleClearForNonExistentState()
        {
            var grain = _fixture.Client.GetGrain<IOrderGrain>(Guid.NewGuid());

            // Clear state without prior writes
            await grain.ClearState();

            // Verify no exception is thrown and grain state is empty
            var items = await grain.GetOrderItems();
            Assert.Empty(items);
        }

        [Fact]
        public async Task GrainStorage_CountersReadWrite()
        {
            var grain = _fixture.Client.GetGrain<ICounterGrain>(1000);

            var count = await grain.GetCount();
            Assert.Equal(0, count);

            await grain.Increment();
            count = await grain.GetCount();
            Assert.Equal(1, count);

            await grain.Increment();
            count = await grain.GetCount();
            Assert.Equal(2, count);
        }

        [Fact]
        public async Task GrainStorage_PlayerGrainReadWrite()
        {
            var grain = _fixture.Client.GetGrain<IPlayerGrain>(2);
            await grain.SetPlayerName("Avi Ron");
            var name = await grain.GetPlayerName();
            Assert.Equal("Avi Ron", name);

            await grain.SetPlayerName("Eli Kopter");
            name = await grain.GetPlayerName();
            Assert.Equal("Eli Kopter", name);

            await grain.Win();
            await grain.Win();
            var score = await grain.GetPlayerScore();
            Assert.Equal(2, score);

            await grain.Lose();
            score = await grain.GetPlayerScore();
            Assert.Equal(1, score);
        }

        [Fact]
        public async Task GrainStorage_OrdersReadWrite()
        {
            var id = Guid.NewGuid();
            var order = _fixture.Client.GetGrain<IOrderGrain>(id);
            Assert.Empty(await order.GetOrderItems());

            await order.AddItem(new Product
            {
                Name = "milk",
                Price = 5
            });

            await order.AddItem(new Product
            {
                Name = "coffee",
                Price = 25
            });

            var items = await order.GetOrderItems();
            Assert.Equal(2, items.Count);

            var totalPrice = await order.GetTotalPrice();
            Assert.Equal(30, totalPrice);

            await order.AddItem(new Product
            {
                Name = "brown rice",
                Price = 15
            });

            await order.SubmitOrder(new Address
            {
                Name = "ayende",
                Street = "11 Aehad Ha'Am",
                City = "Hadera",
                Country = "Israel",
                ZipCode = 12345678
            });

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await order.AddItem(new Product
            {
                Name = "sugar",
                Price = 7
            }));

            Assert.Contains("Cannot add items to an order that was already submitted", ex.Message);

            totalPrice = await order.GetTotalPrice();
            Assert.Equal(45, totalPrice);
        }

        [Fact]
        public async Task GrainStorage_UserGrainRead_Write()
        {
            Guid id = Guid.NewGuid();
            IUser userGrain = _fixture.Client.GetGrain<IUser>(id);
            string name = "user";
            await userGrain.SetName(name);

            string readName = await userGrain.GetName();

            Assert.Equal(name, readName); // Read back previously set name

            Guid id1 = Guid.NewGuid();
            Guid id2 = Guid.NewGuid();
            string name1 = "user1";
            string name2 = "user2";

            IUser otherUser1 = _fixture.Client.GetGrain<IUser>(id1);
            IUser otherUser2 = _fixture.Client.GetGrain<IUser>(id2);
            await otherUser1.SetName(name1);
            await otherUser2.SetName(name2);

            var readName1 = await otherUser1.GetName();
            var readName2 = await otherUser2.GetName();

            Assert.Equal(name1, readName1); // Friend #1 Name
            Assert.Equal(name2, readName2); // Friend #2 Name

            // send friend requests 
            await userGrain.AddFriend(id1);
            await userGrain.AddFriend(id2);

            var friends = await userGrain.GetFriends();
            Assert.Equal(2, friends.Count); // Number of friends
            Assert.Equal(name1, await friends[0].GetName());
            Assert.Equal(name2, await friends[1].GetName());
        }

        [Fact]
        public async Task GrainStorage_CountersStress()
        {
            var numOfUpdates = 10_000;
            List<Task> tasks = [];

            for (int i = 0; i < numOfUpdates; i++)
            {
                tasks.Add(Task.Run(async () =>
                {
                    var grain = _fixture.Client.GetGrain<ICounterGrain>(1234);
                    await grain.Increment();
                }));
            }

            const int timeout = 60_000;
            var done = Task.WhenAll(tasks);
            var timeoutTask = Task.Delay(timeout);
            
            Assert.True(await Task.WhenAny(done, timeoutTask) != timeoutTask, $"tasks failed to completed in {TimeSpan.FromMilliseconds(timeout).TotalSeconds} seconds");    

            var grain = _fixture.Client.GetGrain<ICounterGrain>(1234);
            var count = await grain.GetCount();
            Assert.Equal(numOfUpdates, count);
        }

        [Fact]
        public async Task GrainStorage_ShouldRecoverFromPartialFailure()
        {
            var grain = _fixture.Client.GetGrain<IOrderGrain>(Guid.NewGuid());

            await grain.AddItem(new Product { Name = "Initial Item", Price = 10 });

            // Simulate a failure mid-operation
            await grain.OnBeforeWriteStateAsync(script: "this.id() = 1234");

            await Assert.ThrowsAsync<OrleansException>(async () => await grain.AddItem(new Product { Name = "Should Fail", Price = 15 }));

            // Remove the failure simulation
            await grain.OnBeforeWriteStateAsync(script: string.Empty);


            var items = await grain.GetOrderItems();
            Assert.Single(items); // Ensure only the initial item exists
            Assert.Equal("Initial Item", items[0].Name);
        }


        [Fact]
        public async Task GrainStorage_ShouldHandleHighThroughput()
        {
            int numOperations = 5000;
            var start = 10_000;
            var tasks = Enumerable.Range(start, numOperations)
                .Select(async i =>
                {
                    var grain = _fixture.Client.GetGrain<ICounterGrain>(i);
                    await grain.Increment();
                });

            await Task.WhenAll(tasks);

            foreach (var i in Enumerable.Range(start, numOperations))
            {
                var grain = _fixture.Client.GetGrain<ICounterGrain>(i);
                var count = await grain.GetCount();
                Assert.Equal(1, count);
            }
        }

        [Fact]
        public async Task GrainStorage_ShouldHandleStringKeyGrain()
        {
            //var id = "dell laptop";

            var productDetails = new ProductDetails() { Name = "Laptop", UnitPrice = 1500};

            var grain = _fixture.Client.GetGrain<IProductGrain>(productDetails.Id);
            await grain.SetProduct(productDetails);
            
            // Force grain deactivation
            await grain.ForceDeactivate();

            // Wait briefly to allow deactivation
            await Task.Delay(TimeSpan.FromSeconds(2));

            var inventoryGrain = _fixture.Client.GetGrain<IInventoryGrain>("shop");
            var products = await inventoryGrain.GetAllProductsAsync();

            var product = Assert.Single(products, p => p.Id == productDetails.Id);

            var productGrain = _fixture.Client.GetGrain<IProductGrain>(product.Id);
            var retrievedProduct = await productGrain.GetProduct();
            Assert.NotNull(retrievedProduct);
            Assert.Equal("Laptop", retrievedProduct.Name);
            Assert.Equal(1500, retrievedProduct.UnitPrice);
        }

        [Fact]
        public async Task GrainStorage_ShouldPersistStringKeyAcrossDeactivation()
        {
            var grain = _fixture.Client.GetGrain<IProductGrain>("Products/products/67890");

            await grain.SetProduct(new ProductDetails { Name = "Smartphone", UnitPrice = 800 });

            // Force grain deactivation
            await grain.ForceDeactivate();

            // Wait briefly to allow deactivation
            await Task.Delay(TimeSpan.FromSeconds(2));

            // Reactivate grain
            var reactivatedGrain = _fixture.Client.GetGrain<IProductGrain>("Products/products/67890");
            var retrievedProduct = await reactivatedGrain.GetProduct();

            Assert.NotNull(retrievedProduct);
            Assert.Equal("Smartphone", retrievedProduct.Name);
            Assert.Equal(800, retrievedProduct.UnitPrice);
        }

        [Fact]
        public async Task GrainStorage_ShouldClearStateCorrectly()
        {
            var grain = _fixture.Client.GetGrain<IOrderGrain>(Guid.NewGuid());

            await grain.AddItem(new Product { Name = "ToDelete", Price = 50 });
            var itemsBeforeClear = await grain.GetOrderItems();
            Assert.Single(itemsBeforeClear);

            await grain.ClearState();

            var itemsAfterClear = await grain.GetOrderItems();
            Assert.Empty(itemsAfterClear);

            // Add again to make sure grain is still usable after clear
            await grain.AddItem(new Product { Name = "NewItem", Price = 30 });
            var itemsAfterAdd = await grain.GetOrderItems();
            Assert.Single(itemsAfterAdd);
            Assert.Equal("NewItem", itemsAfterAdd[0].Name);
        }

        [Fact]
        public async Task GrainStorage_ShouldNotRestoreClearedStateAfterReactivation()
        {
            var id = 1;
            var grain = _fixture.Client.GetGrain<IPlayerGrain>(id);

            await grain.SetPlayerName("Temp Player");
            await grain.Win();
            var scoreBefore = await grain.GetPlayerScore();
            Assert.Equal(1, scoreBefore);

            await grain.ClearState();

            // Force grain deactivation
            await grain.ForceDeactivate();
            await Task.Delay(TimeSpan.FromSeconds(2));

            // Reactivate and ensure state was not restored
            var reactivated = _fixture.Client.GetGrain<IPlayerGrain>(id);
            var nameAfter = await reactivated.GetPlayerName();
            var scoreAfter = await reactivated.GetPlayerScore();

            Assert.Null(nameAfter);
            Assert.Equal(0, scoreAfter);
        }


    }
}