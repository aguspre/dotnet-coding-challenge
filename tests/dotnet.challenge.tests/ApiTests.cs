using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using dotnet.challenge.api;
using dotnet.challenge.data.Cache;
using dotnet.challenge.data.Entities;
using dotnet.challenge.tests.Fakes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;

namespace dotnet.challenge.tests;

public sealed class ApiTests : IDisposable
{
    private const int TtlSeconds = 60;

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public ApiTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
            }));
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [Fact]
    public async Task CreateProduct_Returns201_AndTheLocationCanBeFetched()
    {
        var response = await _client.PostAsJsonAsync("/api/products", new { name = "Widget", stock = 5 });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        response.Headers.Location.Should().NotBeNull();

        var fetched = await _client.GetAsync(response.Headers.Location);
        fetched.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadJsonAsync(fetched)).GetProperty("stock").GetInt32().Should().Be(5);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{ "stock": 1 }""")]
    [InlineData("""{ "name": "Widget" }""")]
    [InlineData("""{ "name": "", "stock": 1 }""")]
    [InlineData("""{ "name": "Widget", "stock": -1 }""")]
    [InlineData("""{ "name": "Widget", "stock": "5" }""")]
    public async Task CreateProduct_InvalidBody_Returns400(string body)
    {
        var response = await PostJsonAsync("/api/products", body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData(128, HttpStatusCode.Created)]
    [InlineData(129, HttpStatusCode.BadRequest)]
    public async Task CreateProduct_EnforcesNameLength(int length, HttpStatusCode expected)
    {
        var response = await _client.PostAsJsonAsync(
            "/api/products", new { name = new string('a', length), stock = 1 });

        response.StatusCode.Should().Be(expected);
    }

    [Theory]
    [InlineData("""{ "quantity": 1, "ttlSeconds": 60 }""")]
    [InlineData("""{ "productId": "00000000-0000-0000-0000-000000000000", "quantity": 1, "ttlSeconds": 60 }""")]
    [InlineData("""{ "productId": "not-a-guid", "quantity": 1, "ttlSeconds": 60 }""")]
    [InlineData("""{ "productId": "11111111-1111-1111-1111-111111111111", "ttlSeconds": 60 }""")]
    [InlineData("""{ "productId": "11111111-1111-1111-1111-111111111111", "quantity": 0, "ttlSeconds": 60 }""")]
    [InlineData("""{ "productId": "11111111-1111-1111-1111-111111111111", "quantity": 1 }""")]
    [InlineData("""{ "productId": "11111111-1111-1111-1111-111111111111", "quantity": 1, "ttlSeconds": 0 }""")]
    [InlineData("""{ "productId": "11111111-1111-1111-1111-111111111111", "quantity": "1", "ttlSeconds": 60 }""")]
    [InlineData("""{ "productId": "11111111-1111-1111-1111-111111111111", "quantity": 1, "ttlSeconds": "60" }""")]
    public async Task CreateReservation_InvalidBody_Returns400(string body)
    {
        var response = await PostJsonAsync("/api/reservations", body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task CreateReservation_Returns201_WithLocationStringStatusAndUtcTimes()
    {
        var productId = await CreateProductAsync(stock: 5);

        var response = await ReserveAsync(productId, quantity: 2);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await ReadJsonAsync(response);
        body.GetProperty("status").GetString().Should().Be("Active");
        body.GetProperty("createdAt").GetString().Should().EndWith("Z");
        body.GetProperty("expiresAt").GetString().Should().EndWith("Z");

        var fetched = await _client.GetAsync(response.Headers.Location);
        fetched.StatusCode.Should().Be(HttpStatusCode.OK);
        (await StockAsync(productId)).Should().Be(3);
    }

    [Fact]
    public async Task CreateReservation_InsufficientStock_Returns409_AndKeepsStock()
    {
        var productId = await CreateProductAsync(stock: 1);

        var response = await ReserveAsync(productId, quantity: 2);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ReadJsonAsync(response)).GetProperty("detail").GetString().Should().Be("Insufficient stock.");
        (await StockAsync(productId)).Should().Be(1);
    }

    [Fact]
    public async Task ConfirmThenRelease_IsIdempotent_AndReleasedCannotBeConfirmed()
    {
        var productId = await CreateProductAsync(stock: 5);
        var url = (await ReserveAsync(productId, quantity: 2)).Headers.Location!.AbsolutePath;

        (await _client.PostAsync($"{url}/confirm", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _client.PostAsync($"{url}/confirm", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await StatusAsync(url)).Should().Be("Confirmed");

        (await _client.DeleteAsync(url)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await _client.DeleteAsync(url)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await StatusAsync(url)).Should().Be("Released");
        (await StockAsync(productId)).Should().Be(5);

        (await _client.PostAsync($"{url}/confirm", null)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task ExpiredReservation_IsReportedAndRestocked_AndCannotBeConfirmed()
    {
        var productId = await CreateProductAsync(stock: 5);
        var url = (await ReserveAsync(productId, quantity: 2)).Headers.Location!.AbsolutePath;

        _clock.Advance(TimeSpan.FromSeconds(TtlSeconds + 1));

        (await StatusAsync(url)).Should().Be("Expired");
        (await StockAsync(productId)).Should().Be(5);
        (await _client.PostAsync($"{url}/confirm", null)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await _client.DeleteAsync(url)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await StockAsync(productId)).Should().Be(5);
    }

    [Fact]
    public async Task UnknownIds_Return404()
    {
        var unknown = Guid.NewGuid();

        (await _client.GetAsync($"/api/products/{unknown}")).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
        (await _client.GetAsync($"/api/reservations/{unknown}")).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
        (await _client.PostAsync($"/api/reservations/{unknown}/confirm", null)).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
        (await _client.DeleteAsync($"/api/reservations/{unknown}")).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
        (await ReserveAsync(unknown, quantity: 1)).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("GET", "/api/unknown", HttpStatusCode.NotFound)]
    [InlineData("GET", "/api/products/not-a-guid", HttpStatusCode.NotFound)]
    [InlineData("PUT", "/api/products", HttpStatusCode.MethodNotAllowed)]
    public async Task RequestsThatReachNoAction_ReturnProblemDetails(
        string method, string url, HttpStatusCode expected)
    {
        var response = await _client.SendAsync(new HttpRequestMessage(new HttpMethod(method), url));

        await AssertProblemAsync(response, expected);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public async Task UnhandledException_Returns500ProblemDetails(string environment)
    {
        using var factory = _factory.WithWebHostBuilder(builder => builder
            .UseEnvironment(environment)
            .ConfigureTestServices(services =>
            {
                services.RemoveAll<ISimpleObjectCache<Guid, Product>>();
                services.AddSingleton<ISimpleObjectCache<Guid, Product>, ThrowingCache<Guid, Product>>();
            }));
        using var client = factory.CreateClient();

        var response = await client.GetAsync($"/api/products/{Guid.NewGuid()}");

        await AssertProblemAsync(response, HttpStatusCode.InternalServerError);
        if (environment == "Production")
        {
            (await response.Content.ReadAsStringAsync())
                .Should().NotContain(ThrowingCache<Guid, Product>.FailureMessage);
        }
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        response.StatusCode.Should().Be(expected);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        (await ReadJsonAsync(response)).GetProperty("status").GetInt32().Should().Be((int)expected);
    }

    private async Task<Guid> CreateProductAsync(int stock)
    {
        var response = await _client.PostAsJsonAsync("/api/products", new { name = "Widget", stock });
        response.EnsureSuccessStatusCode();
        return (await ReadJsonAsync(response)).GetProperty("id").GetGuid();
    }

    private Task<HttpResponseMessage> ReserveAsync(Guid productId, int quantity) =>
        _client.PostAsJsonAsync(
            "/api/reservations", new { productId, quantity, ttlSeconds = TtlSeconds });

    private Task<HttpResponseMessage> PostJsonAsync(string url, string json) =>
        _client.PostAsync(url, new StringContent(json, Encoding.UTF8, "application/json"));

    private async Task<int> StockAsync(Guid productId) =>
        (await _client.GetFromJsonAsync<JsonElement>($"/api/products/{productId}"))
            .GetProperty("stock").GetInt32();

    private async Task<string?> StatusAsync(string reservationUrl) =>
        (await _client.GetFromJsonAsync<JsonElement>(reservationUrl)).GetProperty("status").GetString();

    private static Task<JsonElement> ReadJsonAsync(HttpResponseMessage response) =>
        response.Content.ReadFromJsonAsync<JsonElement>();
}
