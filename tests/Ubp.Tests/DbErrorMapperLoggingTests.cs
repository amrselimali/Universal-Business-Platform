using Microsoft.Extensions.Logging;
using Npgsql;
using Ubp.Application.Services;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تسجيل رمز خطأ قاعدة البيانات: المستخدم يرى الرسالة العامة، والسجل يحمل
/// العملية ومعرّف السجل ورمز الخطأ واسم القيد والجدول والعمود ونص الرسالة.
/// </summary>
public sealed class DbErrorMapperLoggingTests
{
    private sealed class CapturingLogger : ILogger
    {
        public string? Message { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) =>
            Message = formatter(state, exception);
    }

    [Fact]
    public void Map_logs_operation_record_and_error_detail()
    {
        var logger = new CapturingLogger();
        var recordId = Guid.NewGuid();
        var ex = new PostgresException(
            "new row violates check constraint", "ERROR", "ERROR", "23514",
            detail: "Failing row contains (0).", hint: null, position: 0,
            internalPosition: 0, internalQuery: null, where: null, schemaName: "public",
            tableName: "booking_lines", columnName: "quantity", dataTypeName: null,
            constraintName: "booking_lines_quantity_check", file: null, line: null,
            routine: null);

        var mapped = DbErrorMapper.Map(ex, logger, "update_opening_balances", recordId);

        Assert.Equal("error.database.check", mapped.Code);
        Assert.NotNull(logger.Message);
        Assert.Contains("update_opening_balances", logger.Message);
        Assert.Contains(recordId.ToString(), logger.Message);
        Assert.Contains("23514", logger.Message);
        Assert.Contains("booking_lines_quantity_check", logger.Message);
        Assert.Contains("booking_lines", logger.Message);
        Assert.Contains("quantity", logger.Message);
        Assert.Contains("violates check constraint", logger.Message);
    }
}
