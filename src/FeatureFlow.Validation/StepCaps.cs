using System.Globalization;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Validation;

/// <summary>
/// The organisation's caps on what one step asks for (docs/05 section 3.1; check 22): the per-step attempts ceiling, and the
/// <c>merge.require_checks</c> and <c>merge.require_tested</c> floors. Run start applies it to every step and a patch to the steps it adds or changes, so
/// the two paths cannot disagree (F1).
/// </summary>
public sealed record StepCaps(long? AttemptsPerStep, Cap<bool>? RequireChecks, Cap<bool>? RequireTested)
{
    public static StepCaps Of(PolicyConfig policy) => new(policy.AttemptsPerStep, policy.RequireChecks, policy.RequireTested);

    /// <summary>The merge floors, by <c>scm.merge</c> input and the policy key that locks it.</summary>
    IEnumerable<(string Input, string Key, Cap<bool>? Cap)> Floors =>
        [("require_checks", "policy.merge.require_checks", RequireChecks), ("require_tested", "policy.merge.require_tested", RequireTested)];

    /// <summary>
    /// How <paramref name="step"/> asks beyond a locked cap, one message each; <paramref name="attempts"/> is its attempt
    /// allowance. A locked floor admits only its own value, written as a literal, or the input left unset (its default is
    /// on): an expression cannot be shown at run start to give that value, so it is refused (LOG 347).
    /// </summary>
    public IEnumerable<string> Breaches(Step step, long attempts)
    {
        if (AttemptsPerStep is { } ceiling && step.ConsumesAttempts && attempts > ceiling)
            yield return $"{step.Id} allows {N(attempts)} attempts, above policy.attempts.ceiling.per_step {N(ceiling)} (F4)";

        if (step.Descriptor?.CountsRaces != true)
            yield break;
        foreach (var (input, key, cap) in Floors)
            if (cap is { Value: true, Locked: true } && step.With?[input] is { } value && (value as YScalar)?.AsBool() != true)
                yield return (value as YScalar)?.AsBool() == false
                    ? $"{step.Id} sets {input} false; {key} is locked true"
                    : $"{step.Id} sets {input} to {ReadableForm.Describe(value, step.Scope)}; {key} is locked true, so {input} must be true or unset";
    }

    static string N(long n) => n.ToString(CultureInfo.InvariantCulture);
}
