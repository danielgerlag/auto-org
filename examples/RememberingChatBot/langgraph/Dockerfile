# Build from repo root:
#   docker build -f examples/RememberingChatBot/langgraph/Dockerfile -t remembering-chatbot-langgraph .
FROM python:3.12-slim
WORKDIR /app
COPY src/python/autoorg-core /app/src/python/autoorg-core
COPY src/mission-control /app/src/mission-control
COPY src/langgraph /app/src/langgraph
RUN pip install --no-cache-dir /app/src/python/autoorg-core /app/src/langgraph
COPY examples/RememberingChatBot/bindings /app/bindings
COPY examples/RememberingChatBot/web /app/web
COPY examples/RememberingChatBot/langgraph /app/langgraph
ENV PORT=8080
EXPOSE 8080
CMD ["python", "/app/langgraph/app.py"]
