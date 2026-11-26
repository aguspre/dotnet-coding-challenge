using System.ComponentModel.DataAnnotations;

namespace dotnet.challenge.api.Models;

public class CreateReservationRequest : IValidatableObject
{
    [Required]
    public Guid? ProductId { get; set; }

    [Range(1, int.MaxValue)]
    public int Quantity { get; set; }

    [Range(1, 3600)]
    public int TtlSeconds { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (ProductId == Guid.Empty)
        {
            yield return new ValidationResult(
                "ProductId must be a non-empty GUID.",
                new[] { nameof(ProductId) });
        }
    }
}
