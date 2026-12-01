CREATE TABLE camera_devices (
    camera_device_id TEXT PRIMARY KEY NOT NULL,
    device_interface_id TEXT UNIQUE,
    device_instance_id TEXT,
    device_name TEXT
);
