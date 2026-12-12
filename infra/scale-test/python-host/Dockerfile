FROM python:3.12-slim
WORKDIR /app
COPY wheels /tmp/wheels
RUN pip install --no-cache-dir --no-index --find-links=/tmp/wheels /tmp/wheels/*.whl && rm -rf /tmp/wheels
COPY autoorg_core /app/autoorg_core
COPY autoorg /app/autoorg
COPY order-mesh.orgir.json /app/order-mesh.orgir.json
COPY aorg.k8s.toml /app/aorg.k8s.toml
COPY server.py /app/server.py
ENV PYTHONPATH=/app
EXPOSE 8080
ENTRYPOINT ["python", "/app/server.py"]
