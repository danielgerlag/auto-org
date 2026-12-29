# RequestBoard

Another app starts work in an organization, a person decides what matters, and an AI app hears about the result.

**[Follow the tutorial](../../docs/ai-apps/tutorial.md).** It needs `aorg-server`, an AI app and Python 3, but no account and no AI model.

| File | What it is |
| :--- | :--- |
| [`requests.aorg`](requests.aorg) | The organization. It approves requests up to $50, and asks you about the rest |
| [`bindings.toml`](bindings.toml) | What it can do on the board, and what it hears from it |
| [`board.py`](board.py) | The practice app: a web page and an MCP server in one file. It supports MCP Events by polling, in about 20 lines |

The core of it is three lines each way. A new request becomes a message:

```toml
[events.new_request]
url = "http://127.0.0.1:4100/mcp"
event = "request.made"
message = "RequestMade"
```

And an answer goes back to the board, and to whoever listens to the organization:

```aorg
actor Desk[request_id: Id] {
  state { what = "" answered = false }

  action answer(approved: Bool) {
    answered = true
    call Board.answer_request(request_id, approved)
    emit RequestAnswered(request_id, what, approved) -> External
  }
}
```

`tests/desktop/request-board.test.mjs` follows the tutorial with these files.
