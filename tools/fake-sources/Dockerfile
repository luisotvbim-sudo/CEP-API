FROM python:3.12-alpine
RUN apk add --no-cache tzdata
WORKDIR /app
COPY server.py ./
COPY holidays-bh.json ./
COPY check.py ./
USER nobody
EXPOSE 8443
CMD ["python", "server.py"]
