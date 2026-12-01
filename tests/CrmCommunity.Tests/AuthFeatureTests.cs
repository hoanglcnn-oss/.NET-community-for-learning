using CrmCommunity.Web.Common.Abstractions;
using CrmCommunity.Web.Features.Auth;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace CrmCommunity.Tests;

public sealed class AuthFeatureTests
{
    [Fact]
    public async Task LoginValidator_Rejects_Empty_And_Invalid_Inputs()
    {
        var validator = new LoginViewModelValidator();

        var invalid = await validator.ValidateAsync(new LoginViewModel
        {
            Email = "not-an-email",
            Password = ""
        });

        Assert.False(invalid.IsValid);
        Assert.Contains(invalid.Errors, e => e.PropertyName == nameof(LoginViewModel.Email));
        Assert.Contains(invalid.Errors, e => e.PropertyName == nameof(LoginViewModel.Password));

        var valid = await validator.ValidateAsync(new LoginViewModel
        {
            Email = "owner@demo.local",
            Password = "DemoUser!2026"
        });

        Assert.True(valid.IsValid);
    }

    [Theory]
    [InlineData("owner", "owner@demo.local")]
    [InlineData("MEMBER", "member@demo.local")]
    [InlineData(" outsider ", "outsider@demo.local")]
    public void DevPersonas_FindByKey_Resolves_Seeded_Accounts(string key, string expectedEmail)
    {
        var persona = DevPersonas.FindByKey(key);
        Assert.NotNull(persona);
        Assert.Equal(expectedEmail, persona!.Email);
    }

    [Fact]
    public void DevPersonas_FindByKey_Returns_Null_For_Unknown()
    {
        Assert.Null(DevPersonas.FindByKey("superadmin"));
        Assert.Null(DevPersonas.FindByKey(""));
        Assert.Null(DevPersonas.FindByKey(null));
    }

    [Fact]
    public async Task DevSwitch_Returns_NotFound_Outside_Development()
    {
        var controller = CreateController(Environments.Production);

        var result = await controller.DevSwitch("owner");

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task DevSwitch_Returns_BadRequest_For_Unknown_Persona_In_Development()
    {
        var controller = CreateController(Environments.Development);

        var result = await controller.DevSwitch("unknown-role");

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public void AccessDenied_Returns_403_View()
    {
        var controller = CreateController(Environments.Development);

        var result = controller.AccessDenied();

        Assert.IsType<ViewResult>(result);
        Assert.Equal(StatusCodes.Status403Forbidden, controller.Response.StatusCode);
    }

    private static AuthController CreateController(string environmentName)
    {
        var controller = new AuthController(
            userManager: null!,
            signInManager: null!,
            loginValidator: new LoginViewModelValidator(),
            currentUser: new StubCurrentUser(),
            environment: new StubWebHostEnvironment(environmentName))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };

        return controller;
    }

    private sealed class StubCurrentUser : ICurrentUser
    {
        public Guid? UserId => null;
        public bool IsAuthenticated => false;
    }

    private sealed class StubWebHostEnvironment(string environmentName) : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "CrmCommunity.Web";
        public string WebRootPath { get; set; } = string.Empty;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
