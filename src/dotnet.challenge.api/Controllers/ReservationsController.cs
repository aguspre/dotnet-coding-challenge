using dotnet.challenge.api.Models;
using dotnet.challenge.api.Services;
using dotnet.challenge.data.Entities;
using Microsoft.AspNetCore.Mvc;

namespace dotnet.challenge.api.Controllers;

[ApiController]
[Route("api/reservations")]
[Produces("application/json")]
public class ReservationsController : ControllerBase
{
    private readonly IInventoryService _inventory;

    public ReservationsController(IInventoryService inventory)
    {
        _inventory = inventory;
    }

    [HttpPost]
    [ProducesResponseType<Reservation>(StatusCodes.Status201Created)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CreateReservation(
        [FromBody] CreateReservationRequest request,
        CancellationToken cancellationToken)
    {
        var (result, reservation) = await _inventory.TryReserveAsync(
            request.ProductId!.Value, request.Quantity, request.TtlSeconds, cancellationToken);

        return result switch
        {
            ReserveResult.Success =>
                CreatedAtAction(nameof(GetReservation), new { id = reservation!.Id }, reservation),
            ReserveResult.ProductNotFound =>
                Problem(statusCode: StatusCodes.Status404NotFound, detail: "Product not found."),
            ReserveResult.InsufficientStock =>
                Problem(statusCode: StatusCodes.Status409Conflict, detail: "Insufficient stock."),
            _ => Problem(statusCode: StatusCodes.Status500InternalServerError)
        };
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType<Reservation>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetReservation(Guid id, CancellationToken cancellationToken)
    {
        var reservation = await _inventory.GetReservationAsync(id, cancellationToken);
        if (reservation is null)
        {
            return NotFound();
        }
        return Ok(reservation);
    }

    [HttpPost("{id:guid}/confirm")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Confirm(Guid id, CancellationToken cancellationToken)
    {
        var result = await _inventory.ConfirmAsync(id, cancellationToken);
        return result switch
        {
            ConfirmResult.Success => Ok(),
            ConfirmResult.AlreadyConfirmed => Ok(),
            ConfirmResult.NotFound => NotFound(),
            ConfirmResult.IllegalState => Problem(
                statusCode: StatusCodes.Status409Conflict,
                detail: "Reservation is not in a confirmable state."),
            _ => Problem(statusCode: StatusCodes.Status500InternalServerError)
        };
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Release(Guid id, CancellationToken cancellationToken)
    {
        var result = await _inventory.ReleaseAsync(id, cancellationToken);
        return result switch
        {
            ReleaseResult.Success => NoContent(),
            ReleaseResult.AlreadyReleased => NoContent(),
            ReleaseResult.NotFound => NotFound(),
            _ => Problem(statusCode: StatusCodes.Status500InternalServerError)
        };
    }
}
