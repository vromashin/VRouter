using VR.RoutePlanner.Infrastructure.Kafka;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Tasks;

/// <summary>
/// Разбор полей приоритета задачи WMS (О-1): <c>priority</c> и <c>isHighestPriority</c>
/// читаются из payload, отсутствие полей дает базовый приоритет WMS.
/// </summary>
public sealed class WmsTaskParserTests
{
    [Fact]
    public void Parse_PriorityAndFlag_ReadFromPayload()
    {
        var task = WmsTaskParser.Parse(Payload(",\"priority\":3,\"isHighestPriority\":true"));

        Assert.NotNull(task);
        Assert.Equal("T-1", task!.TaskId);
        Assert.Equal(3, task.Priority);
        Assert.True(task.IsHighestPriority);
    }

    [Fact]
    public void Parse_NoPriorityFields_DefaultsToWmsPriority()
    {
        var task = WmsTaskParser.Parse(Payload(string.Empty));

        Assert.NotNull(task);
        Assert.Equal(0, task!.Priority);
        Assert.False(task.IsHighestPriority);
    }

    [Fact]
    public void Parse_NegativePriority_Kept()
    {
        var task = WmsTaskParser.Parse(Payload(",\"priority\":-7"));

        Assert.NotNull(task);
        Assert.Equal(-7, task!.Priority);
        Assert.False(task.IsHighestPriority);
    }

    [Theory]
    [InlineData(",\"priority\":\"high\"")]
    [InlineData(",\"priority\":null")]
    [InlineData(",\"isHighestPriority\":1")]
    public void Parse_PriorityOfWrongType_DefaultsToWmsPriority(string fields)
    {
        var task = WmsTaskParser.Parse(Payload(fields));

        Assert.NotNull(task);
        Assert.Equal(0, task!.Priority);
        Assert.False(task.IsHighestPriority);
    }

    /// <summary>Сообщение задачи: обязательные поля плюс проверяемые.</summary>
    private static string Payload(string fields) =>
        "{\"taskId\":\"T-1\",\"areaWmsId\":\"801\",\"createdAt\":\"2026-11-27T10:00:00Z\","
        + "\"actions\":[{\"actionOrder\":1,\"location\":\"wa501\",\"actionType\":0}]"
        + fields
        + "}";
}
