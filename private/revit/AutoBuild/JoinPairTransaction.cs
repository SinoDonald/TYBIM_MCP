// Copyright © 2026 拓源數位科技. All rights reserved. See private/LICENSE.md.
using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;

namespace Tybim.Private.AutoBuild
{
    /// <summary>每組獨立提交；失敗僅回復該組，禁止刪除元素來解決接合錯誤。</summary>
    internal sealed class JoinPairTransaction : IFailuresPreprocessor
    {
        internal bool Committed;
        internal string Error;
        internal List<string> FailureIds = new List<string>();
        private readonly List<string> messages = new List<string>();
        internal static JoinPairTransaction Run(Document doc, string name, Action change, Func<bool> verify)
        {
            var result = new JoinPairTransaction();
            using (var transaction = new Transaction(doc, name))
            {
                try
                {
                    transaction.Start();
                    // Start resets failure options in Revit: configure afterwards.
                    transaction.SetFailureHandlingOptions(transaction.GetFailureHandlingOptions()
                        .SetFailuresPreprocessor(result).SetClearAfterRollback(true));
                    change();
                    doc.Regenerate();
                    if (!verify()) throw new InvalidOperationException("Revit 未形成要求的接合狀態，已復原此組操作。");
                    if (transaction.Commit() != TransactionStatus.Committed)
                        throw new InvalidOperationException(result.messages.Count > 0 ? string.Join("；",result.messages) : "此組交易未提交。");
                    result.Committed = true;
                }
                catch (Autodesk.Revit.Exceptions.RegenerationFailedException) { throw; }
                catch (Exception error) when (!(error is Autodesk.Revit.Exceptions.OperationCanceledException))
                {
                    if (transaction.GetStatus() == TransactionStatus.Started) transaction.RollBack();
                    result.Error = error.Message;
                }
            }
            return result;
        }
        public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
        {
            bool error = false;
            foreach (var failure in accessor.GetFailureMessages())
            {
                var id = failure.GetFailureDefinitionId();
                bool rejectedJoin = id.Equals(BuiltInFailures.JoinElementsFailures.JoiningDisjointWarn)
                    || id.Equals(BuiltInFailures.JoinElementsFailures.CannotJoinElementsWarn)
                    || id.Equals(BuiltInFailures.JoinElementsFailures.CannotKeepJoined);
                if (failure.GetSeverity() == FailureSeverity.Warning && !rejectedJoin) { accessor.DeleteWarning(failure); continue; }
                error = true;
                messages.Add(failure.GetDescriptionText());
                FailureIds.Add(failure.GetFailureDefinitionId().Guid.ToString());
            }
            return error ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
        }
    }
}
