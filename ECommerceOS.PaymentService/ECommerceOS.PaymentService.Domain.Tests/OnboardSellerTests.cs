using System.Reflection;
using ECommerceOS.PaymentService.Application.Common.Interfaces;
using ECommerceOS.PaymentService.Application.Common.Options;
using ECommerceOS.PaymentService.Application.Sellers.Command.OnboardSeller;
using ECommerceOS.PaymentService.Domain.Sellers;
using ECommerceOS.Shared.Result;
using ECommerceOS.Shared.ValueObjects;
using Microsoft.Extensions.Options;
using Xunit;

namespace ECommerceOS.PaymentService.Domain.Tests;

public class OnboardSellerTests
{
    private readonly UserId _user = new(Guid.NewGuid());
    private readonly List<string> _calls = [];
    private SellerAccount? _saved;

    [Fact]
    public async Task FirstCall_CreatesTheAccountWithTheSignInEmail_ThenGrantsTheRole()
    {
        var result = await Onboard();

        Assert.True(result.IsSuccess);
        Assert.Equal(["GetContactAsync", "CreateConnectedAccountAsync ann@example.com", "AddAsync", "AddToSellersAsync", "CreateOnboardingLinkAsync"], _calls);
    }

    [Fact]
    public async Task LaterCall_GrantsTheRoleAgain_WithoutASecondAccount()
    {
        await Onboard();
        _calls.Clear();

        Assert.True((await Onboard()).IsSuccess);
        Assert.Equal(["AddToSellersAsync", "CreateOnboardingLinkAsync"], _calls);
    }

    private Task<Result<OnboardSellerResponse>> Onboard() =>
        new OnboardSellerCommandHandler(
                Fake<ISellerAccountRepository>.With(Answer),
                Fake<IPayoutGateway>.With(Answer),
                Fake<IUserDirectory>.With(Answer),
                Options.Create(new MarketplaceOptions()))
            .Handle(new OnboardSellerCommand(_user, null, null), CancellationToken.None);

    private object Answer(MethodInfo method, object?[] args)
    {
        switch (method.Name)
        {
            case "GetByIdAsync":
                return Task.FromResult(_saved is null
                    ? Result<SellerAccount>.Failure(Error.NotFound("seller", "none"))
                    : Result<SellerAccount>.Success(_saved));
            case "GetContactAsync":
                _calls.Add(method.Name);
                return Task.FromResult(new UserContact("ann@example.com", "Ann"));
            case "CreateConnectedAccountAsync":
                _calls.Add($"{method.Name} {args[1]}");
                return Task.FromResult(Result<string>.Success("acct_1"));
            case "CreateOnboardingLinkAsync":
                _calls.Add(method.Name);
                return Task.FromResult(Result<string>.Success("https://connect.example"));
            case "AddAsync":
                _saved = (SellerAccount)args[0]!;
                _calls.Add(method.Name);
                return Task.CompletedTask;
            case "AddToSellersAsync":
                _calls.Add(method.Name);
                return Task.CompletedTask;
            default:
                throw new NotSupportedException(method.Name);
        }
    }

    /// <summary>Implements an interface with one callback; must be public for DispatchProxy.</summary>
    public class Fake<T> : DispatchProxy where T : class
    {
        private Func<MethodInfo, object?[], object> _answer = null!;

        public static T With(Func<MethodInfo, object?[], object> answer)
        {
            var proxy = Create<T, Fake<T>>();
            ((Fake<T>)(object)proxy)._answer = answer;
            return proxy;
        }

        protected override object Invoke(MethodInfo? method, object?[]? args) => _answer(method!, args ?? []);
    }
}
