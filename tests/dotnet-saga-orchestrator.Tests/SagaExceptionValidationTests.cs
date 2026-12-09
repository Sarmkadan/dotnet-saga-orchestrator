using System;
using Xunit;
using SagaOrchestrator.Core.Exceptions;

namespace SagaOrchestrator.Tests;

public class SagaExceptionValidationTests
{
    private const string MessageProblem = "Message must be non-null and non-empty.";
    private const string SagaIdProblem = "SagaId must be non-null and non-empty when provided.";
    private const string ErrorCodeProblem = "ErrorCode must be non-null and non-empty when provided.";

    // ---------- Validate: null input ----------

    [Fact]
    public void Validate_WithNullException_ThrowsArgumentNullExceptionForValueParameter()
    {
        var ex = Assert.Throws<ArgumentNullException>(() => SagaExceptionValidation.Validate((SagaException?)null));

        Assert.Equal("value", ex.ParamName);
    }

    [Fact]
    public void IsValid_WithNullException_ThrowsArgumentNullExceptionForValueParameter()
    {
        var ex = Assert.Throws<ArgumentNullException>(() => SagaExceptionValidation.IsValid((SagaException?)null));

        Assert.Equal("value", ex.ParamName);
    }

    [Fact]
    public void EnsureValid_WithNullException_ThrowsArgumentNullExceptionForValueParameter()
    {
        var ex = Assert.Throws<ArgumentNullException>(() => SagaExceptionValidation.EnsureValid((SagaException?)null));

        Assert.Equal("value", ex.ParamName);
    }

    // ---------- Validate: happy path ----------

    [Fact]
    public void Validate_WithValidException_ReturnsEmptyList()
    {
        // Arrange
        var exception = new SagaException("Test message");

        // Act
        var problems = SagaExceptionValidation.Validate(exception);

        // Assert
        Assert.Empty(problems);
    }

    [Fact]
    public void Validate_WithAllOptionalFieldsPopulated_ReturnsEmptyList()
    {
        var exception = new SagaException("Test message", "saga_123", "ERR_TIMEOUT");

        var problems = SagaExceptionValidation.Validate(exception);

        Assert.Empty(problems);
    }

    [Fact]
    public void Validate_WithNullSagaIdAndErrorCode_ReturnsEmptyList()
    {
        // SagaId and ErrorCode are optional: null means "not provided" and must not be reported.
        var exception = new SagaException("Test message", (string?)null, (string?)null);

        var problems = SagaExceptionValidation.Validate(exception);

        Assert.Empty(problems);
    }

    // ---------- Validate: Message rule (empty / whitespace) ----------

    [Fact]
    public void Validate_WithEmptyMessage_ReturnsProblem()
    {
        // Arrange
        var exception = new SagaException(string.Empty);

        // Act
        var problems = SagaExceptionValidation.Validate(exception);

        // Assert
        Assert.Single(problems);
        Assert.Equal(MessageProblem, problems[0]);
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("\t")]
    [InlineData("\r\n")]
    [InlineData("   \t  ")]
    public void Validate_WithWhitespaceOnlyMessage_ReturnsMessageProblem(string message)
    {
        var exception = new SagaException(message);

        var problems = SagaExceptionValidation.Validate(exception);

        Assert.Equal(new[] { MessageProblem }, problems);
    }

    [Fact]
    public void Validate_WithDefaultConstructor_IsValid()
    {
        // The parameterless constructor supplies the non-empty message "Saga error".
        var exception = new SagaException();

        var problems = SagaExceptionValidation.Validate(exception);

        Assert.Empty(problems);
    }

    [Fact]
    public void Constructor_WithNullMessage_ThrowsArgumentNullException()
    {
        // The constructor rejects a null message, so an exception with a null message cannot be built
        // through the public API and the validator's null-message branch is not reachable from here.
        var act = () => new SagaException(null!);

        Assert.Throws<ArgumentNullException>(act);
    }

    // ---------- Validate: SagaId rule (empty / whitespace when provided) ----------

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\t\n")]
    public void Validate_WithEmptyOrWhitespaceSagaId_ReturnsSagaIdProblem(string sagaId)
    {
        var exception = new SagaException("Test message", sagaId);

        var problems = SagaExceptionValidation.Validate(exception);

        Assert.Equal(new[] { SagaIdProblem }, problems);
    }

    // ---------- Validate: ErrorCode rule (empty / whitespace when provided) ----------

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("\r")]
    public void Validate_WithEmptyOrWhitespaceErrorCode_ReturnsErrorCodeProblem(string errorCode)
    {
        var exception = new SagaException("Test message", "saga_123", errorCode);

        var problems = SagaExceptionValidation.Validate(exception);

        Assert.Equal(new[] { ErrorCodeProblem }, problems);
    }

    // ---------- Validate: multiple problems ----------

    [Fact]
    public void Validate_WithAllFieldsInvalid_ReturnsAllProblemsInRuleOrder()
    {
        var exception = new SagaException(" ", "", " ");

        var problems = SagaExceptionValidation.Validate(exception);

        Assert.Equal(new[] { MessageProblem, SagaIdProblem, ErrorCodeProblem }, problems);
    }

    // ---------- IsValid ----------

    [Fact]
    public void IsValid_WithValidException_ReturnsTrue()
    {
        // Arrange
        var exception = new SagaException("Test message");

        // Act
        var isValid = SagaExceptionValidation.IsValid(exception);

        // Assert
        Assert.True(isValid);
    }

    [Fact]
    public void IsValid_WithInvalidException_ReturnsFalse()
    {
        // Arrange
        var exception = new SagaException(string.Empty);

        // Act
        var isValid = SagaExceptionValidation.IsValid(exception);

        // Assert
        Assert.False(isValid);
    }

    [Fact]
    public void IsValid_WithEmptySagaId_ReturnsFalse()
    {
        var exception = new SagaException("Test message", "");

        Assert.False(SagaExceptionValidation.IsValid(exception));
    }

    [Fact]
    public void IsValid_WithWhitespaceErrorCode_ReturnsFalse()
    {
        var exception = new SagaException("Test message", "saga_123", " ");

        Assert.False(SagaExceptionValidation.IsValid(exception));
    }

    // ---------- EnsureValid ----------

    [Fact]
    public void EnsureValid_WithValidException_DoesNotThrow()
    {
        // Arrange
        var exception = new SagaException("Test message");

        // Act & Assert
        SagaExceptionValidation.EnsureValid(exception);
    }

    [Fact]
    public void EnsureValid_WithInvalidException_ThrowsArgumentException()
    {
        // Arrange
        var exception = new SagaException(string.Empty);

        // Act & Assert
        Assert.Throws<ArgumentException>(() => SagaExceptionValidation.EnsureValid(exception));
    }

    [Fact]
    public void EnsureValid_WithInvalidException_ThrowsWithExactMessageAndParamName()
    {
        var exception = new SagaException("Test message", "");

        var ex = Assert.Throws<ArgumentException>(() => SagaExceptionValidation.EnsureValid(exception));

        Assert.Equal("value", ex.ParamName);
        Assert.StartsWith($"SagaException is invalid. Problems: {SagaIdProblem}", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EnsureValid_WithMultipleProblems_JoinsProblemsWithSingleSpace()
    {
        var exception = new SagaException(" ", "", " ");

        var ex = Assert.Throws<ArgumentException>(() => SagaExceptionValidation.EnsureValid(exception));

        Assert.StartsWith(
            $"SagaException is invalid. Problems: {MessageProblem} {SagaIdProblem} {ErrorCodeProblem}",
            ex.Message,
            StringComparison.Ordinal);
    }
}
