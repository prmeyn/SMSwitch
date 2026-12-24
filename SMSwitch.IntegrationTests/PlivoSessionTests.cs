using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDbService;
using SMSwitch.Common;
using SMSwitch.Services.Plivo.Database;
using SMSwitch.Services.Plivo.Database.DTOs;

namespace SMSwitch.IntegrationTests
{
	/// <summary>Waiting for Plivo to report a code delivered, as in Production.</summary>
	public sealed class PlivoSessionTests
	{
		private static readonly PlivoNotification Delivered = new(1, "a", "sms", "", "delivered", DateTime.UtcNow, "in-progress", DateTimeOffset.UtcNow);

		private static PlivoDbService Create(TestScope scope)
		{
			var server = scope.NewServer();
			return new PlivoDbService(server.GetRequiredService<MongoService>(), new Production(), server.GetRequiredService<SMSwitchInitializer>(), NullLogger<PlivoDbService>.Instance);
		}

		/// <summary>The report used to be answered "OK" and dropped, so the send looked failed and another provider was tried.</summary>
		[Fact]
		public async Task A_report_that_arrives_before_its_session_is_saved_is_not_lost()
		{
			await using var scope = await TestScope.CreateAsync();
			var plivo = Create(scope);

			var reporting = plivo.UpdateSessionUUID("4512345678", "uuid-1", Delivered, TestContext.Current.CancellationToken);
			await Task.Delay(700, TestContext.Current.CancellationToken);
			await plivo.SetLatestSessionUUID(TestScope.Number, "uuid-1", TestContext.Current.CancellationToken);
			await reporting;

			Assert.True(await plivo.KeepCheckingTheDatabaseIfSentEvery2seconds(TestScope.Number, "uuid-1", DateTimeOffset.UtcNow, TestContext.Current.CancellationToken));
		}

		[Fact]
		public async Task Waiting_reads_one_document_not_the_collection()
		{
			await using var scope = await TestScope.CreateAsync();
			var plivo = Create(scope);
			await plivo.SetLatestSessionUUID(TestScope.Number, "uuid-1", TestContext.Current.CancellationToken);
			await scope.Database.RunCommandAsync<BsonDocument>(new BsonDocument("profile", 2), cancellationToken: TestContext.Current.CancellationToken);

			Assert.False(await plivo.KeepCheckingTheDatabaseIfSentEvery2seconds(TestScope.Number, "uuid-1", DateTimeOffset.UtcNow, TestContext.Current.CancellationToken));

			await scope.Database.RunCommandAsync<BsonDocument>(new BsonDocument("profile", 0), cancellationToken: TestContext.Current.CancellationToken);
			var query = await scope.Database.GetCollection<BsonDocument>("system.profile")
				.Find(new BsonDocument { { "op", "query" }, { "command.find", nameof(PlivoSession) } }).FirstAsync(TestContext.Current.CancellationToken);
			Assert.DoesNotContain("COLLSCAN", query["planSummary"].AsString);
		}

		/// <summary>A newer send for the number replaces the session, so the older one's wait ends.</summary>
		[Fact]
		public async Task Another_sends_report_is_not_taken_for_this_ones()
		{
			await using var scope = await TestScope.CreateAsync();
			var plivo = Create(scope);
			await plivo.SetLatestSessionUUID(TestScope.Number, "uuid-2", TestContext.Current.CancellationToken);
			await plivo.UpdateSessionUUID("4512345678", "uuid-2", Delivered, TestContext.Current.CancellationToken);

			Assert.False(await plivo.KeepCheckingTheDatabaseIfSentEvery2seconds(TestScope.Number, "uuid-1", DateTimeOffset.UtcNow, TestContext.Current.CancellationToken));
		}

		private sealed class Production : IWebHostEnvironment
		{
			public string EnvironmentName { get; set; } = "Production";
			public string ApplicationName { get; set; } = "Tests";
			public string WebRootPath { get; set; } = "";
			public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
			public string ContentRootPath { get; set; } = "";
			public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
		}
	}
}
