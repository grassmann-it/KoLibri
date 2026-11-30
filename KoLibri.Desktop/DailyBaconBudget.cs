
using KoLibri.Daily;

namespace KoLibri.Desktop;

/// <summary>What a BACON top-up in the daily routine may spend, derived from the mall limits in the settings.</summary>
public sealed record BaconTopUpBudget(bool Allowed, int Units, long MaxUnitPrice, long SpendCap, long MeatToOffer, string Note)
{
    /// <summary>The ledger reservation of <see cref="SpendCap"/> (account, KoL day, meat); empty when nothing was reserved.</summary>
    public SpendReservation Reservation { get; init; }
}

/// <summary>
/// The daily BACON top-up goes through the same limits as the Buy button: meat per day (checked against and booked in
/// the shared spend ledger), meat per purchase and units per purchase. A day limit of 0 buys nothing.
/// </summary>
public static class DailyBaconBudget
{
    /// <summary>Checks the limits and reserves the worst-case spend in the ledger. Call <see cref="Finish"/> afterwards.</summary>
    public static BaconTopUpBudget Reserve(
        DesktopSettings settings, MallSpendLedger ledger, string account,
        int needed, long maxUnitPrice, long meat, long meatReserve)
    {
        var perDay = (long)settings.Get("meatPerDay");
        var perPurchase = (long)settings.Get("meatPerPurchase");
        var unitCap = (int)settings.Get("unitsPerPurchase");
        var units = Math.Min(needed, unitCap);
        if (units <= 0 || maxUnitPrice <= 0)
            return new(false, 0, 0, 0, 0, "BACON top-up skipped: nothing to buy or no price limit.");
        if (perDay <= 0)
            return new(false, 0, 0, 0, 0, "BACON top-up skipped: Meat per day is 0 in Settings.");
        var ceiling = Math.Min(maxUnitPrice, perPurchase);
        var cap = Math.Min(units * ceiling, perPurchase);
        if (cap <= 0)
            return new(false, 0, 0, 0, 0, "BACON top-up skipped: Meat per purchase is 0 in Settings.");
        if (!ledger.TryReserve(account, cap, perDay, out var reservation, out var error))
            return new(false, 0, 0, 0, 0, "BACON top-up skipped: " + error);
        return new(true, units, ceiling, cap, Math.Min(meat, meatReserve + cap), "") { Reservation = reservation };
    }

    /// <summary>Units a purchase may ask for so that units × max unit price stays within the reserved spend cap
    /// (the library caps a purchase by quantity and unit price, not by a meat amount).</summary>
    public static int AffordableUnits(BaconTopUpBudget budget)
        => !budget.Allowed || budget.MaxUnitPrice <= 0 ? 0
            : (int)Math.Min(budget.Units, budget.SpendCap / budget.MaxUnitPrice);

    internal static async Task<PurchaseResult> BuyAsync(KolibriSession session, DesktopSettings settings,
        MallSpendLedger ledger, string account, BaconTopUpBudget budget, long meatReserve, CancellationToken cancellationToken)
    {
        var reservation = budget.Reservation;
        var sending = false;
        long spent = 0;
        var unclear = false;
        try
        {
            var order = new PurchaseOrder(DailyRun.Ids.Bacon, AffordableUnits(budget), budget.MaxUnitPrice)
                { MeatReserve = meatReserve };
            var quote = await session.Mall.QuoteAsync(order, cancellationToken);
            var result = await session.Mall.BuyAsync(quote, _ =>
            {
                if (!ledger.BeginSend(ref reservation, (long)settings.Get("meatPerDay"), out var error))
                    return ValueTask.FromResult(GuardDecision.Deny(error ?? "The spend ledger refused the purchase."));
                sending = true;
                return ValueTask.FromResult(GuardDecision.Allow);
            }, cancellationToken);
            spent = result.MeatSpent;
            unclear = result.Status == PurchaseStatus.Unclear;
            return result;
        }
        catch
        {
            unclear = sending;
            throw;
        }
        finally
        {
            Finish(ledger, account, budget with { Reservation = reservation }, spent, unclear);
        }
    }

    /// <summary>Books the real spend and releases the rest of the reservation. An unclear outcome stays counted.</summary>
    public static void Finish(MallSpendLedger ledger, string account, BaconTopUpBudget budget, long spent, bool unclear)
    {
        if (!budget.Allowed) return;
        var reservation = budget.Reservation;
        if (reservation.IsEmpty)
        {
            // A budget built without a ledger reservation (tests, older callers): book by account, in one call, so
            // the spend and the released rest come out of the same open reservation.
            if (unclear) { ledger.MarkUnclear(account, budget.SpendCap); return; }
            ledger.SettlePartial(account, budget.SpendCap, Math.Clamp(spent, 0, budget.SpendCap));
            return;
        }
        // Finishing the same reservation twice changes nothing: the ledger only finishes reservations it still holds.
        if (unclear) { ledger.MarkUnclear(reservation); return; }
        ledger.SettlePartial(reservation, Math.Clamp(spent, 0, reservation.Amount));   // the rest is released
    }
}
