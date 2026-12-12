using System;
using System.Collections.Generic;

namespace FastContracts {
  /// <summary>Reports fixed validation or evaluation failures for command conditions.</summary>
  public enum CommandConditionError {
    None,
    InvalidRequest,
    InvalidExpression,
    HasIndexOutOfRange,
    TooManyFlags,
    TooManyExpressions,
    ExpressionTooLong
  }

  /// <summary>Batch of caller-parsed condition headers. It contains no command body text.</summary>
  public sealed class CommandConditionRequest {
    public const int MaxFlags = 4096;
    public const int MaxExpressions = 1024;
    public const int MaxExpressionLength = 1024;

    public bool HasArguments { get; set; }
    public bool[] Has { get; set; }
    public List<string> Expressions { get; set; }

    /// <summary>Checks sizes and the restricted legacy condition-header grammar.</summary>
    public CommandConditionError Validate(out int expressionIndex) {
      expressionIndex = -1;
      if (Has == null || Expressions == null) return CommandConditionError.InvalidRequest;
      if (Has.Length > MaxFlags) return CommandConditionError.TooManyFlags;
      if (Expressions.Count > MaxExpressions) return CommandConditionError.TooManyExpressions;

      var seen = new HashSet<string>(StringComparer.Ordinal);
      for (var i = 0; i < Expressions.Count; i++) {
        var expression = Expressions[i];
        if (string.IsNullOrEmpty(expression)) {
          expressionIndex = i;
          return CommandConditionError.InvalidExpression;
        }
        if (expression.Length > MaxExpressionLength) {
          expressionIndex = i;
          return CommandConditionError.ExpressionTooLong;
        }
        if (!seen.Add(expression)) {
          expressionIndex = i;
          return CommandConditionError.InvalidExpression;
        }
        if (expression == "?" || expression == "!?") continue;
        foreach (var character in expression) {
          if (!(character >= '0' && character <= '9') && character != '&' && character != '|' &&
              character != '!' && character != '(' && character != ')') {
            expressionIndex = i;
            return CommandConditionError.InvalidExpression;
          }
        }
      }

      return CommandConditionError.None;
    }
  }

  /// <summary>Boolean outcomes in the same order as the request's unique expressions.</summary>
  public sealed class CommandConditionResponse {
    public CommandConditionError Error { get; set; }
    public int ErrorExpressionIndex { get; set; } = -1;
    public bool[] Results { get; set; }

    /// <summary>Checks that a successful reply has exactly one result per requested expression.</summary>
    public bool Validate(CommandConditionRequest request) {
      if (request == null || Error < CommandConditionError.None ||
          Error > CommandConditionError.ExpressionTooLong) return false;
      if (request.Validate(out _) != CommandConditionError.None) return false;
      if (Error == CommandConditionError.None) {
        return ErrorExpressionIndex == -1 && Results != null &&
               Results.Length == request.Expressions?.Count;
      }
      return Results == null && ErrorExpressionIndex >= -1 &&
             ErrorExpressionIndex < (request.Expressions?.Count ?? 0);
    }
  }
}
