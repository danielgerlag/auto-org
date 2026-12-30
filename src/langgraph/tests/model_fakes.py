"""Model drivers over a fake client."""
from autoorg import ModelDrivers
from autoorg.foundry_drivers import FoundryModelDriver


def foundry_drivers(client) -> ModelDrivers:
    driver = FoundryModelDriver({})
    driver.client = driver.turn_client = client
    return ModelDrivers([driver])
