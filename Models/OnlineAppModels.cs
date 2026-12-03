namespace DashChecker.Models;

public sealed record OnlineVehicleInfo(
    string VehicleId,
    string PlateNo,
    string VehicleNo,
    string VehicleCode,
    DateTime? GpsDate,
    DateTime? UpdateDate);

public sealed record OnlineTripInfo(
    string VehicleNo,
    string PlateNo,
    string UserName,
    DateTime PickupDate,
    DateTime? DropOffDate,
    decimal Km,
    decimal EmptyKm,
    decimal TotalKm,
    decimal WaitTimeMinutes,
    decimal WaitCharge,
    decimal Charge,
    decimal RealCharge,
    string TripId,
    string FromPlaceName,
    string ToPlaceName)
{
    public TimeSpan Duration => DropOffDate.HasValue && DropOffDate.Value >= PickupDate
        ? DropOffDate.Value - PickupDate
        : TimeSpan.Zero;
}

public sealed record OnlineTripResult(
    string AreaCode,
    DateTime FromAt,
    DateTime ToAt,
    IReadOnlyList<OnlineVehicleInfo> Vehicles,
    IReadOnlyList<OnlineTripInfo> Trips);

public sealed record OnlineAppApplyResult(int CurrentTrips, int MatchedTrips);
