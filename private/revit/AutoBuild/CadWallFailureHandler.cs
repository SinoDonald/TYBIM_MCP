// Copyright © 2026 拓源數位科技. All rights reserved. See private/LICENSE.md.
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace Tybim.Private.AutoBuild
{
    internal sealed class CadWallFailureHandler : IFailuresPreprocessor
    {
        private readonly HashSet<long> owned;
        private readonly HashSet<string> attempted = new HashSet<string>();
        internal int WarningCount { get; private set; }
        internal List<string> RecoveredJoins { get; } = new List<string>();
        internal CadWallFailureHandler(HashSet<long> owned) { this.owned = owned; }

        internal static void StartTransaction(Transaction transaction, CadWallFailureHandler handler)
        {
            // Revit resets all failure options on Start. Attaching before Start
            // silently loses the preprocessor, so always start then attach.
            if (transaction.Start() != TransactionStatus.Started)
                throw new System.InvalidOperationException("建牆交易無法啟動。");
            var options = transaction.GetFailureHandlingOptions();
            options.SetFailuresPreprocessor(handler);
            options.SetClearAfterRollback(true);
            transaction.SetFailureHandlingOptions(options);
        }

        public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
        {
            bool resolved = false;
            foreach (var failure in accessor.GetFailureMessages())
            {
                if (failure.GetSeverity() == FailureSeverity.Warning)
                {
                    accessor.DeleteWarning(failure); WarningCount++; continue;
                }
                if (!failure.GetFailureDefinitionId().Equals(BuiltInFailures.JoinElementsFailures.CannotKeepJoined)) continue;
                var ids = failure.GetFailingElementIds().Concat(failure.GetAdditionalElementIds()).Distinct().ToList();
                // Never detach pre-existing model elements, delete walls, or resolve
                // arbitrary errors. Only Revit's explicit unjoin resolution is allowed.
                if (ids.Count == 0 || ids.Any(id => !owned.Contains(id.Value))) continue;
                string key = string.Join(",", ids.Select(id => id.Value).OrderBy(id => id));
                if (attempted.Contains(key) || !failure.HasResolutionOfType(FailureResolutionType.DetachElements)
                    || !accessor.IsFailureResolutionPermitted(failure, FailureResolutionType.DetachElements)) continue;
                attempted.Add(key);
                failure.SetCurrentResolutionType(FailureResolutionType.DetachElements);
                accessor.ResolveFailure(failure);
                RecoveredJoins.Add(key);
                resolved = true;
            }
            // Retry failure processing after applying a resolution. If it persists,
            // attempted prevents an endless loop and the enclosing operation rolls back.
            return resolved ? FailureProcessingResult.ProceedWithCommit : FailureProcessingResult.Continue;
        }
    }
}
