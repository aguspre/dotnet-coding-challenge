using System.ComponentModel.DataAnnotations;
using System.Reflection;
using dotnet.challenge.api.Controllers;
using dotnet.challenge.api.Models;
using dotnet.challenge.api.Services;
using dotnet.challenge.data.Cache;
using dotnet.challenge.data.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace dotnet.challenge.tests;

public class ReservationsControllerTests
{
    private static (ReservationsController Controller, InventoryService Service) CreateController()
    {
        var service = new InventoryService(
            new SimpleObjectCache<Guid, Product>(),
            new SimpleObjectCache<Guid, Reservation>());
        return (new ReservationsController(service), service);
    }

    [Fact]
    public async Task CreateReservation_Success_Returns201CreatedWithLocationRoute()
    {
        var (controller, service) = CreateController();
        var product = await service.CreateProductAsync("Widget", 5);

        var actionResult = await controller.CreateReservation(new CreateReservationRequest
        {
            ProductId = product.Id,
            Quantity = 2,
            TtlSeconds = 60
        }, CancellationToken.None);

        var created = actionResult.Should().BeOfType<CreatedAtActionResult>().Subject;
        created.StatusCode.Should().Be(StatusCodes.Status201Created);
        created.ActionName.Should().Be(nameof(ReservationsController.GetReservation));

        var reservation = created.Value.Should().BeOfType<Reservation>().Subject;
        created.RouteValues!["id"].Should().Be(reservation.Id);
        reservation.ProductId.Should().Be(product.Id);
        reservation.Quantity.Should().Be(2);
    }

    [Fact]
    public async Task CreateReservation_InsufficientStock_Returns409Conflict()
    {
        var (controller, service) = CreateController();
        var product = await service.CreateProductAsync("Widget", 1);

        var actionResult = await controller.CreateReservation(new CreateReservationRequest
        {
            ProductId = product.Id,
            Quantity = 5,
            TtlSeconds = 60
        }, CancellationToken.None);

        var conflict = actionResult.Should().BeOfType<ObjectResult>().Subject;
        conflict.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        conflict.Value.Should().BeOfType<ProblemDetails>();
    }

    [Fact]
    public async Task CreateReservation_UnknownProduct_Returns404NotFound()
    {
        var (controller, _) = CreateController();

        var actionResult = await controller.CreateReservation(new CreateReservationRequest
        {
            ProductId = Guid.NewGuid(),
            Quantity = 1,
            TtlSeconds = 60
        }, CancellationToken.None);

        var notFound = actionResult.Should().BeOfType<ObjectResult>().Subject;
        notFound.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        notFound.Value.Should().BeOfType<ProblemDetails>();
    }

    [Fact]
    public async Task GetReservation_UnknownId_Returns404NotFound()
    {
        var (controller, _) = CreateController();

        var actionResult = await controller.GetReservation(Guid.NewGuid(), CancellationToken.None);

        actionResult.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public void ReleaseEndpoint_UsesHttpDeleteRoute()
    {
        var method = typeof(ReservationsController).GetMethod(nameof(ReservationsController.Release));
        method.Should().NotBeNull();

        var deleteAttr = method!.GetCustomAttribute<HttpDeleteAttribute>();
        deleteAttr.Should().NotBeNull();
        deleteAttr!.Template.Should().Be("{id:guid}");
    }

    [Fact]
    public void CreateReservationRequest_MissingOrEmptyProductId_FailsValidation()
    {
        var missingProductId = new CreateReservationRequest
        {
            ProductId = null,
            Quantity = 1,
            TtlSeconds = 60
        };
        var emptyProductId = new CreateReservationRequest
        {
            ProductId = Guid.Empty,
            Quantity = 1,
            TtlSeconds = 60
        };

        Validate(missingProductId).Should().NotBeEmpty();
        Validate(emptyProductId).Should().NotBeEmpty();
    }

    [Fact]
    public void CreateProductRequest_MissingOrNegativeStock_FailsValidation()
    {
        var missingStock = new CreateProductRequest
        {
            Name = "Widget",
            Stock = null
        };
        var negativeStock = new CreateProductRequest
        {
            Name = "Widget",
            Stock = -1
        };
        var zeroStock = new CreateProductRequest
        {
            Name = "Widget",
            Stock = 0
        };

        Validate(missingStock).Should().NotBeEmpty();
        Validate(negativeStock).Should().NotBeEmpty();
        Validate(zeroStock).Should().BeEmpty();
    }

    private static List<ValidationResult> Validate(object model)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(model, new ValidationContext(model), results, validateAllProperties: true);
        return results;
    }
}
