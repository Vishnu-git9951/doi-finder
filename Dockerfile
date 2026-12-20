# Stage 1: build & publish
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY DOIFinder/DOIFinder.csproj DOIFinder/
RUN dotnet restore DOIFinder/DOIFinder.csproj

COPY DOIFinder/ DOIFinder/
RUN dotnet publish DOIFinder/DOIFinder.csproj -c Release -o /app/publish --no-restore

# Stage 2: runtime
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

# Create storage directories
RUN mkdir -p storage/uploads storage/outputs storage/jobs storage/references \
    storage/queue/pending storage/queue/processing storage/queue/completed \
    storage/failed storage/temp

COPY --from=build /app/publish .

ENV ASPNETCORE_ENVIRONMENT=Production
ENV ASPNETCORE_URLS=http://+:8080
ENV Storage__BasePath=/app/storage

EXPOSE 8080

ENTRYPOINT ["dotnet", "DOIFinder.dll"]
