namespace McpToolContractTests.Tests;

/// <summary>A tiny MCP server written in POSIX sh, used to exercise the child-process transport.</summary>
internal static class ShellServer
{
    public const string EchoTools = """{"tools":[{"name":"echo","inputSchema":{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}}]}""";

    public static string Script(string toolsJson = EchoTools) => $$$"""
        while IFS= read -r line; do
          case "$line" in
            *'"id":'*) id=$(printf '%s' "$line" | sed -n 's/.*"id":\([0-9][0-9]*\).*/\1/p'); [ -z "$id" ] && id=null ;;
            *'"method":"'*) continue ;;
            *) printf '{"jsonrpc":"2.0","id":null,"error":{"code":-32700,"message":"Parse error"}}\n'; continue ;;
          esac
          case "$line" in
            *'"method":"initialize"'*) R='{"protocolVersion":"2025-06-18","capabilities":{"tools":{}},"serverInfo":{"name":"sh-server","version":"1"}}' ;;
            *'"method":"tools/list"'*) R='{{{toolsJson}}}' ;;
            *'"method":"ping"'*) R='{}' ;;
            *'"method":"tools/call"'*'"name":"echo"'*'"text":"'*) R='{"content":[{"type":"text","text":"ok"}]}' ;;
            *'"method":"tools/call"'*'"name":"echo"'*) R='{"content":[{"type":"text","text":"bad arguments"}],"isError":true}' ;;
            *'"method":"tools/call"'*) printf '{"jsonrpc":"2.0","id":%s,"error":{"code":-32602,"message":"invalid params"}}\n' "$id"; continue ;;
            *) printf '{"jsonrpc":"2.0","id":%s,"error":{"code":-32601,"message":"method not found"}}\n' "$id"; continue ;;
          esac
          printf '{"jsonrpc":"2.0","id":%s,"result":%s}\n' "$id" "$R"
        done
        """;

    public static bool Available => File.Exists("/bin/sh");
}
