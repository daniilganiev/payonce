using System.Reflection;
using Microsoft.Extensions.Options;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace PayOnce.Bot;

public sealed record MessageContext(Message Message, User From, string Text)
{
    public long ChatId => Message.Chat.Id;

    /// <summary>"/start@MyBot payload" → "/start"; null for plain text.</summary>
    public string? Command => Text.StartsWith('/') ? Text.Split(' ', 2)[0].Split('@')[0] : null;
}

public sealed record CallbackContext(CallbackQuery Query, Message Message, string Data)
{
    public long ChatId => Message.Chat.Id;
    public User From => Query.From;
}

/// <summary>Handles slash commands. New commands are picked up automatically (see AddBotHandlers).</summary>
public interface ICommandHandler
{
    IReadOnlyCollection<string> Commands { get; }
    bool OwnerOnly { get; }
    Task HandleAsync(MessageContext context, CancellationToken ct);
}

/// <summary>Handles inline button presses whose callback data it recognises.</summary>
public interface ICallbackHandler
{
    bool CanHandle(string data);
    bool OwnerOnly { get; }
    Task HandleAsync(CallbackContext context, CancellationToken ct);
}

/// <summary>Takes free text when a conversation step expects it (for example, the text of a reminder).</summary>
public interface ITextInputHandler
{
    bool OwnerOnly { get; }
    Task<bool> TryHandleAsync(MessageContext context, CancellationToken ct);
}

public sealed class OwnerAccess(IOptions<BotOptions> options)
{
    public bool IsConfigured => options.Value.OwnerChatId != 0;
    public bool IsOwner(long chatId) => IsConfigured && options.Value.OwnerChatId == chatId;
}

/// <summary>
/// Routes every update to the handler that owns it. The owner check lives here, in one place,
/// so a seller-only handler cannot forget it.
/// </summary>
public sealed class UpdateRouter(
    ITelegramBotClient bot,
    OwnerAccess owner,
    IEnumerable<ICommandHandler> commands,
    IEnumerable<ICallbackHandler> callbacks,
    IEnumerable<ITextInputHandler> textInputs)
{
    public Task HandleAsync(Update update, CancellationToken ct) => update switch
    {
        { Message: { Text: { } text, From: { } from } message } => OnMessageAsync(new MessageContext(message, from, text), ct),
        { CallbackQuery: { Data: { } data, Message: { } message } query } => OnCallbackAsync(new CallbackContext(query, message, data), ct),
        _ => Task.CompletedTask,
    };

    private async Task OnMessageAsync(MessageContext context, CancellationToken ct)
    {
        var isOwner = owner.IsOwner(context.ChatId);

        foreach (var input in textInputs.Where(i => !i.OwnerOnly || isOwner))
            if (await input.TryHandleAsync(context, ct))
                return;

        var handler = context.Command is { } command ? commands.FirstOrDefault(h => h.Commands.Contains(command)) : null;
        if (handler is null)
        {
            await bot.SendMessage(context.ChatId, "Нажмите /start, чтобы посмотреть, что здесь продаётся.", cancellationToken: ct);
            return;
        }

        if (handler.OwnerOnly && !isOwner)
        {
            await bot.SendMessage(context.ChatId,
                owner.IsConfigured
                    ? "Режим продавца доступен только владельцу магазина."
                    : $"Режим продавца не настроен. Ваш chat id: <code>{context.ChatId}</code> — укажите его в настройке Bot:OwnerChatId.",
                ParseMode.Html, cancellationToken: ct);
            return;
        }

        await handler.HandleAsync(context, ct);
    }

    private async Task OnCallbackAsync(CallbackContext context, CancellationToken ct)
    {
        var handler = callbacks.FirstOrDefault(h => h.CanHandle(context.Data));
        if (handler is null)
        {
            await bot.AnswerCallbackQuery(context.Query.Id, cancellationToken: ct);
            return;
        }

        if (handler.OwnerOnly && !owner.IsOwner(context.ChatId))
        {
            await bot.AnswerCallbackQuery(context.Query.Id, "Только для владельца магазина", cancellationToken: ct);
            return;
        }

        await handler.HandleAsync(context, ct);
    }
}

public static class BotHandlerRegistration
{
    /// <summary>Registers every command, button and text-input handler in the assembly: a new feature is a new class.</summary>
    public static IServiceCollection AddBotHandlers(this IServiceCollection services)
    {
        var handlerInterfaces = new[] { typeof(ICommandHandler), typeof(ICallbackHandler), typeof(ITextInputHandler) };
        var types = Assembly.GetExecutingAssembly().GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && t.GetInterfaces().Intersect(handlerInterfaces).Any());

        foreach (var type in types)
        {
            services.AddScoped(type);
            foreach (var contract in type.GetInterfaces().Intersect(handlerInterfaces))
                services.AddScoped(contract, sp => sp.GetRequiredService(type));
        }

        return services;
    }
}
