FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
WORKDIR /app

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY ["Trading.Mcx/Trading.Mcx.csproj", "Trading.Mcx/"]
COPY ["Trading.Application/Trading.Application.csproj", "Trading.Application/"]
COPY ["Trading.Domain/Trading.Domain.csproj", "Trading.Domain/"]
RUN dotnet restore "Trading.Mcx/Trading.Mcx.csproj"
COPY . .
WORKDIR "/src/Trading.Mcx"
RUN dotnet build "Trading.Mcx.csproj" -c Release -o /app/build

FROM build AS publish
RUN dotnet publish "Trading.Mcx.csproj" -c Release -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "Trading.Mcx.dll"]
