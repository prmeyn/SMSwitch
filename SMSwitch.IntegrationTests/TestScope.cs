using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDbService;
using SMSwitch.Common;
using SMSwitch.Common.DTOs;
using SMSwitch.Countries.Database;
using SMSwitch.Database;
using SMSwitch.Database.DTOs;

namespace SMSwitch.IntegrationTests
{
	/// <summary>
	/// One test's own database, dropped afterwards, with the real services and fake providers.
	/// <see cref="NewServer"/> adds another set of services on the same database, standing in for a
	/// second server.
	/// </summary>
	internal sealed class TestScope : IAsyncDisposable
	{
		private readonly string _databaseName = "SMSwitchTestDb_" + Guid.NewGuid().ToString("N");
		private readonly List<ServiceProvider> _servers = [];

		public FakeProvider Twilio { get; } = new();
		public FakeProvider Plivo { get; } = new();

		public static MobileNumber Number => new() { CountryIsoCodeString = "DK", CountryPhoneCode = "+45", PhoneNumber = "12345678" };

		private readonly int? _sessionLimit;

		private TestScope(int? sessionLimit) => _sessionLimit = sessionLimit;

		private readonly List<string> _log = [];

		/// <summary>Everything logged, exceptions included, as a real sink would write it.</summary>
		public IReadOnlyList<string> Log { get { lock (_log) { return [.. _log]; } } }

		private sealed class Capture(List<string> log) : ILoggerProvider, ILogger
		{
			public ILogger CreateLogger(string categoryName) => this;
			public void Dispose() { }
			public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
			public bool IsEnabled(LogLevel logLevel) => true;
			public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
			{
				lock (log)
				{
					log.Add($"{formatter(state, exception)}\n{exception}");
				}
			}
		}

		public static async Task<TestScope> CreateAsync(int? sessionLimit = null)
		{
			var scope = new TestScope(sessionLimit);
			await scope.NewServer().GetRequiredService<SMSwitchDbService>().StartAsync(TestContext.Current.CancellationToken);
			return scope;
		}

		public ServiceProvider NewServer()
		{
			var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
			{
				["MongoDbSettings:ConnectionString"] = Environment.GetEnvironmentVariable("MONGODB_CONNECTION_STRING") ?? "mongodb://localhost:27017",
				["MongoDbSettings:DatabaseName"] = _databaseName,
				["SMSwitchSettings:SupportedCountriesIsoCodes:0"] = "DK",
				["SMSwitchSettings:Controls:MaximumFailedAttemptsToVerify"] = "3",
				["SMSwitchSettings:Controls:MaxRoundRobinAttempts"] = "2",
				["SMSwitchSettings:Controls:MaximumUnverifiedSessionsPerHour"] = _sessionLimit?.ToString(),
				["SMSwitchSettings:Controls:PriorityBasedOnCountryPhoneCode:45:0"] = "Twilio",
				["SMSwitchSettings:Controls:PriorityBasedOnCountryPhoneCode:45:1"] = "Plivo",
				["SMSwitchSettings:Controls:FallBackPriority:0"] = "Twilio",
			}).Build();

			var services = new ServiceCollection();
			services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(new Capture(_log)));
			services.AddSingleton<IConfiguration>(configuration);
			services.AddMongoDbServices();
			services.AddSMSwitchServices();
			// The last keyed registration wins, so these replace the real providers.
			services.AddKeyedSingleton<IServiceMobileNumbers>(SmsProvider.Twilio, Twilio);
			services.AddKeyedSingleton<IServiceMobileNumbers>(SmsProvider.Plivo, Plivo);

			var server = services.BuildServiceProvider();
			_servers.Add(server);
			return server;
		}

		/// <summary>A service of its own per call, as each request gets.</summary>
		public SMSwitchService Request(ServiceProvider? server = null) => (server ?? _servers[0]).CreateScope().ServiceProvider.GetRequiredService<SMSwitchService>();

		public Task<SMSwitchResponseSendOTP> SendOtp(byte cooldown = 60, ServiceProvider? server = null) =>
			Request(server).SendOTP(Number, [], UserAgent.WebBrowser, resendCooldownPeriodInSeconds: cooldown, deliveryConfirmationTimeoutInSeconds: 10);

		public Task<SMSwitchResponseVerifyOTP> Verify(string otp) => Request().VerifyOTP(Number, otp);

		public IMongoDatabase Database => _servers[0].GetRequiredService<MongoService>().Database;

		public Task<List<SMSwitchSession>> Sessions() => Database.GetCollection<SMSwitchSession>(nameof(SMSwitchSession)).Find(_ => true).ToListAsync();

		public async ValueTask DisposeAsync()
		{
			foreach (var server in _servers)
			{
				await server.GetRequiredService<MongoService>().ConnectionRecorded;
			}
			// Not cancellable: a cancelled test must still drop its database.
			await Database.Client.DropDatabaseAsync(_databaseName);
			foreach (var server in _servers)
			{
				await server.DisposeAsync();
			}
		}
	}
}
