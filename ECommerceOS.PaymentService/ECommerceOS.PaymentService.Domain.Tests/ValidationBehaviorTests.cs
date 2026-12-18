using ECommerceOS.Shared.DTOs.Command;
using ECommerceOS.Shared.Result;
using ECommerceOS.PaymentService.Application.Common.Behaviors;
using FluentValidation;
using Xunit;

namespace ECommerceOS.PaymentService.Domain.Tests;

public class ValidationBehaviorTests
{
    public record PlainCommand(string Name) : ICommand;
    public record ValueCommand(string Name) : ICommand<string>;

    private sealed class AsyncNameValidator<T> : AbstractValidator<T>
    {
        public AsyncNameValidator(Func<T, string> name)
        {
            RuleFor(c => c).MustAsync(async (c, _) =>
            {
                await Task.Yield();
                return name(c) != "bad";
            }).WithMessage("Name is bad");
        }
    }

    [Fact]
    public async Task InvalidCommandWithValue_ReturnsTypedFailure_WithoutCallingHandler()
    {
        var called = false;
        var result = await new ValidationBehavior<ValueCommand, Result<string>>(
                [new AsyncNameValidator<ValueCommand>(c => c.Name)])
            .Handle(new ValueCommand("bad"), _ =>
            {
                called = true;
                return Task.FromResult(Result<string>.Success("ok"));
            }, CancellationToken.None);

        Assert.False(called);
        Assert.NotNull(result);
        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorType.Validation, result.Error!.Type);
        Assert.Equal("Name is bad", result.Error.Description);
    }

    [Fact]
    public async Task InvalidPlainCommand_ReturnsFailureWithError()
    {
        var result = await new ValidationBehavior<PlainCommand, Result>(
                [new AsyncNameValidator<PlainCommand>(c => c.Name)])
            .Handle(new PlainCommand("bad"), _ => Task.FromResult(Result.Success()), CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("Name is bad", result.Error!.Description);
    }

    [Fact]
    public async Task ValidCommand_ReachesHandler()
    {
        var result = await new ValidationBehavior<ValueCommand, Result<string>>(
                [new AsyncNameValidator<ValueCommand>(c => c.Name)])
            .Handle(new ValueCommand("good"), _ => Task.FromResult(Result<string>.Success("ok")), CancellationToken.None);

        Assert.Equal("ok", result.Value);
    }
}
