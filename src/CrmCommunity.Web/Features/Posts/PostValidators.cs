using FluentValidation;

namespace CrmCommunity.Web.Features.Posts;

public sealed class CreatePostViewModelValidator : AbstractValidator<CreatePostViewModel>
{
    public const int MaxContentLength = 5000;

    public CreatePostViewModelValidator()
    {
        RuleFor(x => x.GroupId)
            .NotEqual(Guid.Empty).WithMessage("Vui lòng chọn nhóm.");

        RuleFor(x => x.Content)
            .Must(content => !string.IsNullOrWhiteSpace(content))
            .WithMessage("Vui lòng nhập nội dung bài viết.")
            .Must(content => content is null || content.Trim().Length <= MaxContentLength)
            .WithMessage($"Nội dung tối đa {MaxContentLength} ký tự.");
    }
}

public sealed class EditPostViewModelValidator : AbstractValidator<EditPostViewModel>
{
    public EditPostViewModelValidator()
    {
        RuleFor(x => x.Content)
            .Must(content => !string.IsNullOrWhiteSpace(content))
            .WithMessage("Vui lòng nhập nội dung bài viết.")
            .Must(content => content is null || content.Trim().Length <= CreatePostViewModelValidator.MaxContentLength)
            .WithMessage($"Nội dung tối đa {CreatePostViewModelValidator.MaxContentLength} ký tự.");
    }
}
