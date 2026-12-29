using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Interpreter;

/// <summary>
/// Answers to interventions (docs/01 section 7.2), aborting a run, a step that cannot answer, and the values a
/// shell needs to carry out a step: its evaluated inputs, and a child run's outcome.
/// </summary>
public sealed partial class RunCore
{
}
