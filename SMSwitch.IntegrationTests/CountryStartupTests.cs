using EarthCountriesInfo;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using SMSwitch.Countries.Database;
using SMSwitch.Countries.Database.DTOs;

namespace SMSwitch.IntegrationTests
{
	public sealed class CountryStartupTests
	{
		[Fact]
		public async Task Servers_starting_together_on_an_empty_database_all_start()
		{
			await using var scope = await TestScope.CreateAsync();
			var servers = Enumerable.Range(0, 6).Select(_ => scope.NewServer().GetRequiredService<CountryDbService>()).ToList();

			await Task.WhenAll(servers.Select(server => server.StartAsync(TestContext.Current.CancellationToken)));

			Assert.Equal(EarthCountriesInfo.Countries.CountryPropertiesDictionary.Count, (await servers[0].GetAllCountriesFromDb()).Count);
		}

		[Fact]
		public async Task A_restart_keeps_learned_lengths_and_restores_package_data()
		{
			await using var scope = await TestScope.CreateAsync();
			var countries = scope.NewServer().GetRequiredService<CountryDbService>();
			await countries.StartAsync(TestContext.Current.CancellationToken);
			var fresh = (await countries.GetAllCountriesFromDb()).ToDictionary(country => country.CountryCode, country => country.ToBson());

			await countries.FeedbackAsync("45", 13, CountryIsoCode.DK, TestContext.Current.CancellationToken);
			await scope.Database.GetCollection<CountryInfo>(nameof(CountryInfo)).UpdateOneAsync(
				country => country.CountryCode == "DK", Builders<CountryInfo>.Update.Set(country => country.CountryPhoneCode, "0"),
				cancellationToken: TestContext.Current.CancellationToken);

			var restarted = scope.NewServer().GetRequiredService<CountryDbService>();
			await restarted.StartAsync(TestContext.Current.CancellationToken);

			var after = (await restarted.GetAllCountriesFromDb()).ToDictionary(country => country.CountryCode);
			Assert.Equal("45", after["DK"].CountryPhoneCode);
			Assert.True(after["DK"].IsSupported);
			Assert.Equal(new string('#', 13), after["DK"].ValidLengthsAndFormat!["13"]);
			// Every other document is exactly what a first start wrote.
			Assert.All(after.Values.Where(country => country.CountryCode != "DK"), country => Assert.Equal(fresh[country.CountryCode], country.ToBson()));
		}
	}
}
