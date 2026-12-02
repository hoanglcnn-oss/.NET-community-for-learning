using FluentValidation;

namespace CrmCommunity.Web.Features.Comments;

public sealed class CreateCommentViewModelValidator : AbstractValidator<CreateCommentViewModel>
{
    public const int MaxContentLength = 1000;

    public CreateCommentViewModelValidator()
    {
        RuleFor(x => x.Content)
            .Must(c => !string.IsNullOrWhiteSpace(c))
            .WithMessage("Vui lòng nhập nội dung bình luận.")
            .Must(c => c is null || c.Trim().Length <= MaxContentLength)
            .WithMessage($"Bình luận tối đa {MaxContentLength} ký tự.");
    }
}

public sealed class EditCommentViewModelValidator : AbstractValidator<EditCommentViewModel>
{
    public EditCommentViewModelValidator()
    {
        RuleFor(x => x.Content)
            .Must(c => !string.IsNullOrWhiteSpace(c))
            .WithMessage("Vui lòng nhập nội dung bình luận.")
            .Must(c => c is null || c.Trim().Length <= CreateCommentViewModelValidator.MaxContentLength)
            .WithMessage($"Bình luận tối đa {CreateCommentViewModelValidator.MaxContentLength} ký tự.");
    }
}
