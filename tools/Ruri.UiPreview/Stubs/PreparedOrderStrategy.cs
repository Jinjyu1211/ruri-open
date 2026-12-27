using Ruri.Core.Models;
using Ruri.Planning.Market;

namespace Ruri;

// Same shape as the record declared in RuriPlugin.cs, which the harness does not compile
// (RuriPlugin needs live Dalamud services).
internal sealed record PreparedOrderStrategy(
    MaterialStrategyResult Result,
    string? Json,
    PurchaseConfirmationSummary PurchaseConfirmation);
