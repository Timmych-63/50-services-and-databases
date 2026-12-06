# Independent test runner image (temporary container, profile "test").
# Black-box pytest suite: HTTP-only checks plus read-only PostgreSQL
# observations. Application sources are NOT included in this image.
FROM python:3.12-slim AS test-runner

WORKDIR /tests

COPY tests/integration/requirements.txt .
RUN pip install --no-cache-dir -r requirements.txt

COPY tests/integration/ .

CMD ["pytest", "--tb=short", "-v"]
