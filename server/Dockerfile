FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
WORKDIR /src
COPY Lernumi.Api.csproj ./
RUN dotnet restore Lernumi.Api.csproj
COPY . .
RUN dotnet publish Lernumi.Api.csproj -c Release --no-restore -o /publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble
WORKDIR /app
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/* \
    && install -d -o www-data -g www-data /app/storage/app/private /app/storage/app/public
COPY --from=build /publish ./
ENV ASPNETCORE_URLS=http://+:8000
EXPOSE 8000
USER www-data
ENTRYPOINT ["dotnet", "Lernumi.Api.dll"]
