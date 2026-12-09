namespace triaxis.CommandLine;

using Microsoft.Extensions.Logging;

class DefaultCommandExecutor : ICommandExecutor
{
    private readonly IReadOnlyList<InvocationMiddleware> _middlewares;
    private readonly IReadOnlyList<ExceptionMapper> _exceptionMappers;
    private readonly ILoggerFactory _loggerFactory;
    private readonly bool _hasLogger;

    public DefaultCommandExecutor(
        IEnumerable<InvocationMiddleware> middlewares,
        IEnumerable<ExceptionMapper> exceptionMappers,
        ILoggerFactory loggerFactory,
        IEnumerable<ILoggerProvider> loggerProviders)
    {
        _middlewares = middlewares.ToArray();
        // User-registered mappers get first say; the built-in CommandErrorException
        // mapping stays as the final fallback so it keeps working with zero config.
        _exceptionMappers =
        [
            .. exceptionMappers,
            static (Exception e) => e is CommandErrorException c
                ? new CommandError(c.ExitCode, c.Message, c.MessageArguments)
                : null,
        ];
        _loggerFactory = loggerFactory;
        // A replaced factory (e.g. Serilog.Extensions.Hosting's) logs without any registered provider
        _hasLogger = loggerFactory is not LoggerFactory || loggerProviders.Any();
    }

    public async Task ExecuteAsync(InvocationContext context, Func<Task> command)
    {
        try
        {
            Func<InvocationContext, Task> chain = _ => command();
            for (int i = _middlewares.Count - 1; i >= 0; i--)
            {
                var mw = _middlewares[i];
                var next = chain;
                chain = ctx => mw(ctx, next);
            }

            await chain(context);

            if (context.InvocationResult is not null)
            {
                await context.InvocationResult.EnsureCompleteAsync(context.GetCancellationToken());
            }
        }
        catch (Exception e) when (Map(e) is { } error)
        {
            context.ExitCode = error.ExitCode;
            ILogger logger = _hasLogger
                ? _loggerFactory.CreateLogger(context.CommandType.FullName ?? context.CommandType.Name)
                : new TextWriterLogger(context.ParseResult.InvocationConfiguration.Error);
            LogError(logger, error);
        }
    }

    private static void LogError(ILogger logger, CommandError error)
    {
        try
        {
            logger.LogError(error.MessageTemplate, error.MessageArguments);
        }
        catch (Exception e)
        {
            // A template the logger cannot render (typically more holes than arguments)
            // would otherwise escape here, replacing the error with silence and losing
            // the mapped exit code to System.CommandLine's default handler.
            logger.LogError(
                "{MessageTemplate} [{MessageArguments}] (message template could not be rendered: {Reason})",
                error.MessageTemplate,
                string.Join(", ", error.MessageArguments),
                e.GetBaseException().Message);
        }
    }

    private sealed class TextWriterLogger(TextWriter writer) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => writer.WriteLine(formatter(state, exception));
    }

    private CommandError? Map(Exception exception)
    {
        foreach (var mapper in _exceptionMappers)
        {
            if (mapper(exception) is { } error)
            {
                return error;
            }
        }
        return null;
    }
}
