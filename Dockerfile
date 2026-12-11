# A Boleta em .NET 10: uma imagem só, com os três executáveis (a API, a bolsa simulada e o painel).
# O docker-compose.yml escolhe qual roda em cada contêiner. O HAProxy, o Toxiproxy, o PostgreSQL e o CoreDNS são imagens prontas.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props Boleta.slnx ./
COPY src/ src/
RUN dotnet publish src/Boleta.Api -c Release -o /app/api \
 && dotnet publish src/Boleta.Bolsa -c Release -o /app/bolsa \
 && dotnet publish src/Boleta.Painel -c Release -o /app/painel

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app /app
ENV DOTNET_gcServer=0
