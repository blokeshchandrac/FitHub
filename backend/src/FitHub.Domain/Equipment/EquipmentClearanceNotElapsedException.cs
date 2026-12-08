namespace FitHub.Domain.Equipment;

public sealed class EquipmentClearanceNotElapsedException()
    : InvalidOperationException("Clearance has not remained confirmed for the required grace period.");
