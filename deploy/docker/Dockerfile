# One image recipe for every service. Build from the repository root:
#   docker build -f deploy/docker/Dockerfile \
#     --build-arg PROJECT=ECommerceOS.PaymentService/ECommerceOS.PaymentService.WebApi/ECommerceOS.PaymentService.WebApi.csproj \
#     --build-arg ASSEMBLY=ECommerceOS.PaymentService.WebApi .
# The CDK stack in deploy/cdk builds and pushes these images for you.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG PROJECT
WORKDIR /src
COPY . .
# Works around a protoc crash on ARM64; see the script.
ENV PROTOBUF_PROTOC=/src/deploy/docker/protoc
RUN dotnet publish "$PROJECT" -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
ARG ASSEMBLY
WORKDIR /app
COPY --from=build /app/publish .
ENV ASSEMBLY_NAME=${ASSEMBLY} \
    ASPNETCORE_HTTP_PORTS=8080
# 8080: HTTP/1.1 (REST, health). 8081: HTTP/2 cleartext for gRPC, enabled per service through Kestrel settings.
EXPOSE 8080 8081
USER $APP_UID
ENTRYPOINT ["sh", "-c", "exec dotnet \"$ASSEMBLY_NAME.dll\""]
