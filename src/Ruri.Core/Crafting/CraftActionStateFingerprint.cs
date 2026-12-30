using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Ruri.Core.Crafting;

/// <summary>
/// Stable fingerprint of every observed step field that can affect action choice or availability.
/// Session identity and revision are bound separately by <see cref="CraftActionRequest"/>.
/// </summary>
public static class CraftActionStateFingerprint
{
    public static string Compute(StepState step)
    {
        ArgumentNullException.ThrowIfNull(step);

        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(step.Index);
            writer.Write(step.Durability);
            writer.Write(step.Progress);
            writer.Write(step.Quality);
            writer.Write(step.RemainingCP);
            writer.Write((int)step.Condition);
            writer.Write((int)step.PreviousAction);
            writer.Write(step.InnerQuietStacks);
            writer.Write(step.WasteNotSteps);
            writer.Write(step.ManipulationSteps);
            writer.Write(step.VenerationSteps);
            writer.Write(step.InnovationSteps);
            writer.Write(step.GreatStridesSteps);
            writer.Write(step.FinalAppraisalSteps);
            writer.Write(step.MuscleMemorySteps);
            writer.Write(step.SteadyHandSteps);
            writer.Write(step.SteadyHandLeft);
            writer.Write(step.MaterialMiracleLeft);
            writer.Write(step.MaterialMiracleMs > 0);
            writer.Write(step.ExpedienceSteps);
            writer.Write(step.CarefulObservationLeft);
            writer.Write(step.HeartAndSoulAvailable);
            writer.Write(step.HasHeartAndSoul);
            writer.Write(step.TrainedPerfectionAvailable);
            writer.Write(step.HasTrainedPerfection);
            writer.Write(step.QuickInnovationAvailable);
        }

        return Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length))));
    }
}
