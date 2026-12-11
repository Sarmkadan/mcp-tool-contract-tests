using System.Text.Json.Nodes;

namespace McpToolContractTests.Tests;

/// <summary>Problem classification and result handling of <see cref="JsonRpcResponse.Parse"/> and <see cref="JsonRpcResponse.EnsureSuccess"/>.</summary>
public sealed class JsonRpcTests
{
    [Theory]
    [InlineData("\"boom\"")]
    [InlineData("null")]
    [InlineData("[]")]
    public void ErrorThatIsNotAnObject_IsAProblem(string error)
    {
        var response = Parse($"{{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":{error}}}");

        Assert.False(response.IsSuccess);
        Assert.Equal("'error' is not an object", response.Problem);
        Assert.Null(response.Error);
        Assert.Equal("1", response.Id!.ToJsonString());
    }

    [Fact]
    public void ErrorWithoutCode_IsAProblem()
    {
        var response = Parse("{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":{\"message\":\"m\"}}");

        Assert.False(response.IsSuccess);
        Assert.Equal("'error.code' is missing or not an integer", response.Problem);
        Assert.Null(response.Error);
    }

    [Theory]
    [InlineData("1.5")]
    [InlineData("\"x\"")]
    [InlineData("null")]
    public void ErrorCodeThatIsNotAnInteger_IsAProblem(string code)
    {
        var response = Parse($"{{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":{{\"code\":{code},\"message\":\"m\"}}}}");

        Assert.False(response.IsSuccess);
        Assert.Equal("'error.code' is missing or not an integer", response.Problem);
        Assert.Null(response.Error);
    }

    [Theory]
    [InlineData("-32602")]
    [InlineData("-32602.0")]
    public void ErrorCodeThatIsAnIntegerValue_IsAccepted(string code)
    {
        var response = Parse($"{{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":{{\"code\":{code},\"message\":\"m\"}}}}");

        Assert.Null(response.Problem);
        Assert.NotNull(response.Error);
        Assert.Equal(-32602, response.Error.Code);
        Assert.False(response.IsSuccess);
    }

    [Fact]
    public void ErrorWithoutMessage_IsAProblem()
    {
        var response = Parse("{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":{\"code\":-32602}}");

        Assert.False(response.IsSuccess);
        Assert.Equal("'error.message' is missing or not a string", response.Problem);
        Assert.Null(response.Error);
    }

    [Theory]
    [InlineData("5")]
    [InlineData("null")]
    [InlineData("[\"m\"]")]
    public void ErrorMessageThatIsNotAString_IsAProblem(string message)
    {
        var response = Parse($"{{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":{{\"code\":-32602,\"message\":{message}}}}}");

        Assert.False(response.IsSuccess);
        Assert.Equal("'error.message' is missing or not a string", response.Problem);
        Assert.Null(response.Error);
    }

    [Fact]
    public void ResponseWithResultAndError_IsAProblem_AndKeepsBoth()
    {
        var response = Parse("{\"jsonrpc\":\"2.0\",\"id\":3,\"result\":{\"ok\":true},\"error\":{\"code\":-1,\"message\":\"m\"}}");

        Assert.False(response.IsSuccess);
        Assert.Equal("response contains both 'result' and 'error'", response.Problem);
        Assert.NotNull(response.Error);
        Assert.Equal(-1, response.Error.Code);
        Assert.Equal("{\"ok\":true}", response.Result!.ToJsonString());
    }

    [Fact]
    public void ResponseWithNeitherResultNorError_IsAProblem()
    {
        var response = Parse("{\"jsonrpc\":\"2.0\",\"id\":3}");

        Assert.False(response.IsSuccess);
        Assert.Equal("response contains neither 'result' nor 'error'", response.Problem);
        Assert.Null(response.Result);
        Assert.Null(response.Error);
    }

    [Fact]
    public void SuccessResponse_SetsResult()
    {
        var response = Parse("{\"jsonrpc\":\"2.0\",\"id\":3,\"result\":{\"tools\":[]}}");

        Assert.True(response.IsSuccess);
        Assert.Null(response.Problem);
        Assert.Null(response.Error);
        Assert.Equal("{\"tools\":[]}", response.Result!.ToJsonString());
    }

    [Fact]
    public void NullResult_IsASuccessWithNullResult_AndEnsureSuccessRejectsIt()
    {
        var response = Parse("{\"jsonrpc\":\"2.0\",\"id\":3,\"result\":null}");

        Assert.True(response.IsSuccess);
        Assert.Null(response.Problem);
        Assert.Null(response.Result);

        var ex = Assert.Throws<McpProtocolException>(() => response.EnsureSuccess("ping"));
        Assert.Equal("'ping' returned a null result.", ex.Message);
    }

    [Theory]
    [InlineData("\"text\"")]
    [InlineData("[1,2]")]
    public void NonObjectResult_IsAccepted(string result)
    {
        var response = Parse($"{{\"jsonrpc\":\"2.0\",\"id\":3,\"result\":{result}}}");

        Assert.True(response.IsSuccess);
        Assert.Null(response.Problem);
        Assert.Equal(result, response.Result!.ToJsonString());
    }

    [Fact]
    public void ErrorData_IsPreserved()
    {
        var response = Parse("{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":{\"code\":-32000,\"message\":\"m\",\"data\":{\"retry\":3,\"tags\":[\"a\"]}}}");

        Assert.NotNull(response.Error);
        Assert.Equal("{\"retry\":3,\"tags\":[\"a\"]}", response.Error.Data!.ToJsonString());
    }

    [Fact]
    public void ErrorWithoutData_HasNullData()
    {
        var response = Parse("{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":{\"code\":-32000,\"message\":\"m\"}}");

        Assert.NotNull(response.Error);
        Assert.Null(response.Error.Data);
    }

    [Theory]
    [InlineData("\"abc\"", "\"abc\"")]
    [InlineData("7", "7")]
    public void Id_IsEchoedAsSent(string id, string expected)
    {
        var response = Parse($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{}}}}");

        Assert.Equal(expected, response.Id!.ToJsonString());
    }

    [Fact]
    public void Parse_CopiesResult_SoLaterChangesToSourceDoNotShowUp()
    {
        var source = JsonNode.Parse("{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"count\":1}}")!.AsObject();
        var response = JsonRpcResponse.Parse(source);

        source["result"]!["count"] = 99;

        Assert.Equal("{\"count\":1}", response.Result!.ToJsonString());
    }

    [Fact]
    public void Parse_CopiesErrorData_SoLaterChangesToSourceDoNotShowUp()
    {
        var source = JsonNode.Parse("{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":{\"code\":-1,\"message\":\"m\",\"data\":{\"n\":1}}}")!.AsObject();
        var response = JsonRpcResponse.Parse(source);

        source["error"]!["data"]!["n"] = 2;
        source["error"]!["message"] = "changed";

        Assert.NotNull(response.Error);
        Assert.Equal("{\"n\":1}", response.Error.Data!.ToJsonString());
        Assert.Equal("m", response.Error.Message);
    }

    [Fact]
    public void EnsureSuccess_ReturnsResult_ForSuccess()
    {
        var response = Parse("{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"a\":1}}");

        Assert.Same(response.Result, response.EnsureSuccess("tools/list"));
    }

    [Fact]
    public void EnsureSuccess_ThrowsMalformed_ForProblem()
    {
        var response = Parse("{\"jsonrpc\":\"2.0\",\"id\":1}");

        var ex = Assert.Throws<McpProtocolException>(() => response.EnsureSuccess("tools/list"));
        Assert.Equal("Malformed response to 'tools/list': response contains neither 'result' nor 'error'", ex.Message);
    }

    [Fact]
    public void EnsureSuccess_ThrowsWithCodeAndMessage_ForJsonRpcError()
    {
        var response = Parse("{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":{\"code\":-32602,\"message\":\"Invalid params\"}}");

        var ex = Assert.Throws<McpProtocolException>(() => response.EnsureSuccess("tools/call"));
        Assert.Equal("'tools/call' failed with JSON-RPC error -32602: Invalid params", ex.Message);
    }

    [Fact]
    public void EnsureSuccess_ReportsMalformed_WhenResultAndErrorBothPresent()
    {
        var response = Parse("{\"jsonrpc\":\"2.0\",\"id\":3,\"result\":{},\"error\":{\"code\":-1,\"message\":\"m\"}}");

        var ex = Assert.Throws<McpProtocolException>(() => response.EnsureSuccess("tools/call"));
        Assert.Equal("Malformed response to 'tools/call': response contains both 'result' and 'error'", ex.Message);
    }

    private static JsonRpcResponse Parse(string json) => JsonRpcResponse.Parse(JsonNode.Parse(json)!.AsObject());
}
