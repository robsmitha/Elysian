using System.Text.Json;
using FluentValidation;

namespace Elysian.Application.Features.RichText
{
    /// <summary>
    /// The check on save as a validation rule, so what is wrong with formatted words is said under the field
    /// they were typed in, before a handler runs.
    /// </summary>
    public static class RichTextRules
    {
        /// <param name="options">The tags and limits of this field, which may depend on the rest of the request</param>
        /// <param name="whenEmpty">What to say when there are no words at all; null when the field may be left empty</param>
        /// <param name="also">A rule of the field's own, run on a document that passed. Returns what is wrong, or null.</param>
        /// <param name="typedTags">For a field with tags: refuse braces typed as words (<see cref="RichText.ParseTagged"/>)</param>
        public static void Document<T>(this IRuleBuilderInitial<T, JsonElement?> rule, RichTextPreset preset, Func<T, RichTextOptions> options,
            string? whenEmpty = null, Func<T, RichDoc, string?>? also = null, bool typedTags = true) => rule.Custom((value, context) =>
            {
                var given = options(context.InstanceToValidate);
                var result = typedTags && given.Tags is { Count: > 0 } ? RichText.ParseTagged(value, preset, given) : RichText.Parse(value, preset, given);
                foreach (var problem in result.Problems)
                {
                    context.AddFailure(problem);
                }
                if (!result.Ok)
                {
                    return;
                }
                if (result.Doc == null)
                {
                    if (whenEmpty != null)
                    {
                        context.AddFailure(whenEmpty);
                    }
                    return;
                }
                if (also?.Invoke(context.InstanceToValidate, result.Doc) is { } wrong)
                {
                    context.AddFailure(wrong);
                }
            });

        public static void Document<T>(this IRuleBuilderInitial<T, JsonElement?> rule, RichTextPreset preset, RichTextOptions options,
            string? whenEmpty = null, Func<T, RichDoc, string?>? also = null, bool typedTags = true) => rule.Document(preset, _ => options, whenEmpty, also, typedTags);
    }
}
