using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using MongoDbService;
using SMSwitch.Common;
using SMSwitch.Common.DTOs;
using SMSwitch.Database;
using SMSwitch.Services.Plivo.Database.DTOs;

namespace SMSwitch.Services.Plivo.Database
{
	public sealed class PlivoDbService : IHostedService
	{
		private IMongoCollection<PlivoSession> _plivoSessionCollection;
		private IWebHostEnvironment _hostingEnvironment;
		private readonly SMSwitchInitializer _smSwitchInitializer;
		private readonly ILogger<PlivoDbService> _logger;
		private static readonly TimeSpan _sessionWait = TimeSpan.FromSeconds(3);

		public PlivoDbService(
			MongoService mongoService,
			IWebHostEnvironment hostingEnvironment,
			SMSwitchInitializer smSwitchInitializer,
			ILogger<PlivoDbService> logger)
		{
			_plivoSessionCollection = mongoService.Database.GetCollection<PlivoSession>(nameof(PlivoSession), new MongoCollectionSettings() { ReadConcern = ReadConcern.Majority, WriteConcern = WriteConcern.WMajority });
			_hostingEnvironment = hostingEnvironment;
			_smSwitchInitializer = smSwitchInitializer;
			_logger = logger;
		}

		/// <summary>
		/// This collection had no expiry at all, so it kept a document for every number ever texted,
		/// for good. The document is keyed by number and replaced on each new send, so TimeStamp
		/// tracks the most recent one and the TTL reaps numbers that have gone quiet. Retention
		/// follows the same SessionRetentionDays setting as the session collections.
		/// </summary>
		public async Task StartAsync(CancellationToken cancellationToken)
		{
			var sessionRetentionDays = _smSwitchInitializer.SmsControls.SessionRetentionDays;

			await TtlIndexes.EnsureAsync(
				_plivoSessionCollection,
				$"{nameof(PlivoSession.TimeStamp)}.DateTime",
				sessionRetentionDays > 0 ? TimeSpan.FromDays(sessionRetentionDays) : null,
				_logger,
				cancellationToken);
		}

		public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

		internal async Task SetLatestSessionUUID(MobileNumber mobileWithCountryCode, string sessionUUID, CancellationToken cancellationToken = default)
		{
			var filter = getFilter(mobileWithCountryCode);
			var options = new ReplaceOptions { IsUpsert = true };
			await _plivoSessionCollection.ReplaceOneAsync(filter, new PlivoSession() { CountryPhoneCodeAndPhoneNumber = mobileWithCountryCode.CountryPhoneCodeAndPhoneNumber, SessionUUID = sessionUUID, TimeStamp = DateTimeOffset.UtcNow }, options, cancellationToken);
		}

		internal async Task UpdateSessionUUID(string mobileNumberCountryPhoneCodeAndPhoneNumber, string sessionUUID, PlivoNotification plivoNotification, CancellationToken cancellationToken = default)
		{
			var filter = getFilter(mobileNumberCountryPhoneCodeAndPhoneNumber, sessionUUID);
			// Appending with a single $push rather than reading the document, mutating the list and
			// replacing it: notifications for the same session can arrive concurrently, and a
			// read-modify-write drops all but the last of them.
			var update = Builders<PlivoSession>.Update.Push(t => t.Notifications, plivoNotification);

			// Plivo can report before SetLatestSessionUUID has saved the session it belongs to, and is
			// answered "OK", so the report would not come again. Give the session a moment to appear.
			var deadline = DateTimeOffset.UtcNow.Add(_sessionWait);
			while ((await _plivoSessionCollection.UpdateOneAsync(filter, update, cancellationToken: cancellationToken)).MatchedCount == 0
				&& DateTimeOffset.UtcNow < deadline)
			{
				await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
			}
		}

		private FilterDefinition<PlivoSession> getFilter(string mobileNumberCountryPhoneCodeAndPhoneNumber, string sessionUUID)
		{
			return Builders<PlivoSession>.Filter.Eq(t => t.CountryPhoneCodeAndPhoneNumber, mobileNumberCountryPhoneCodeAndPhoneNumber) & getFilter(sessionUUID);
		}

		private FilterDefinition<PlivoSession> getFilter(string sessionUUID)
		{
			return Builders<PlivoSession>.Filter.Eq(t => t.SessionUUID, sessionUUID);
		}

		private FilterDefinition<PlivoSession> getFilter(MobileNumber mobileWithCountryCode)
		{
			var idAsString = mobileWithCountryCode.CountryPhoneCodeAndPhoneNumber;
			return Builders<PlivoSession>.Filter.Eq(t => t.CountryPhoneCodeAndPhoneNumber, idAsString);
		}

		internal async Task<string?> GetLatestSessionUUID(MobileNumber mobileWithCountryCode, CancellationToken cancellationToken = default)
		{
			var filter = getFilter(mobileWithCountryCode);
			var sessionInDb = await _plivoSessionCollection.Find(filter).FirstOrDefaultAsync(cancellationToken);
			return sessionInDb?.SessionUUID;
		}

		internal async Task ClearSessionUUID(MobileNumber mobileWithCountryCode, CancellationToken cancellationToken = default)
		{
			var filter = getFilter(mobileWithCountryCode);
			await _plivoSessionCollection.DeleteManyAsync(filter, cancellationToken);
		}

		internal async Task<bool> KeepCheckingTheDatabaseIfSentEvery2seconds(MobileNumber mobileWithCountryCode, string sessionUUID, DateTimeOffset expiry, CancellationToken cancellationToken = default)
		{
			if (!_hostingEnvironment.IsProduction())
			{
				return true;
			}
			// By number too, which is the _id: on the UUID alone every look read the whole collection.
			var filter = getFilter(mobileWithCountryCode.CountryPhoneCodeAndPhoneNumber, sessionUUID);
			var sessionInDb = await _plivoSessionCollection.Find(filter).FirstOrDefaultAsync(cancellationToken);
			if (sessionInDb is not null)
			{
				if (sessionInDb.Notifications.Any(n => n.channelStatus == "delivered"))
				{
					return true;
				}
				else if (sessionInDb.Notifications.Any(n => n.channelStatus == "failed") || DateTimeOffset.UtcNow >= expiry || cancellationToken.IsCancellationRequested)
				{
					return false;
				}
				else
				{
					await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
					return await KeepCheckingTheDatabaseIfSentEvery2seconds(mobileWithCountryCode, sessionUUID, expiry, cancellationToken);
				}
			}
			return false;
		}
	}
}
