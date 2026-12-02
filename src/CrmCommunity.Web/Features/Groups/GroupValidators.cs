using FluentValidation;

namespace CrmCommunity.Web.Features.Groups;

public sealed class CreateGroupViewModelValidator : AbstractValidator<CreateGroupViewModel>
{
    public const int MinNameLength = 2;
    public const int MaxNameLength = 120;
    public const int MaxDescriptionLength = 500;

    public CreateGroupViewModelValidator()
    {
        RuleFor(x => x.Name)
            .Must(name => !string.IsNullOrWhiteSpace(name))
            .WithMessage("Vui lòng nhập tên nhóm.")
            .Must(name => name is null || (name.Trim().Length >= MinNameLength && name.Trim().Length <= MaxNameLength))
            .WithMessage($"Tên nhóm phải từ {MinNameLength} đến {MaxNameLength} ký tự.");

        RuleFor(x => x.Description)
            .Must(desc => desc is null || desc.Trim().Length <= MaxDescriptionLength)
            .WithMessage($"Mô tả tối đa {MaxDescriptionLength} ký tự.");
    }
}

public sealed class EditGroupViewModelValidator : AbstractValidator<EditGroupViewModel>
{
    public EditGroupViewModelValidator()
    {
        RuleFor(x => x.Name)
            .Must(name => !string.IsNullOrWhiteSpace(name))
            .WithMessage("Vui lòng nhập tên nhóm.")
            .Must(name => name is null || (name.Trim().Length >= CreateGroupViewModelValidator.MinNameLength && name.Trim().Length <= CreateGroupViewModelValidator.MaxNameLength))
            .WithMessage($"Tên nhóm phải từ {CreateGroupViewModelValidator.MinNameLength} đến {CreateGroupViewModelValidator.MaxNameLength} ký tự.");

        RuleFor(x => x.Description)
            .Must(desc => desc is null || desc.Trim().Length <= CreateGroupViewModelValidator.MaxDescriptionLength)
            .WithMessage($"Mô tả tối đa {CreateGroupViewModelValidator.MaxDescriptionLength} ký tự.");
    }
}
