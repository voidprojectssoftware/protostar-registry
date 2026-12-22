# What the registry keeps: everything else in this module can be made again.

resource "aws_db_subnet_group" "registry" {
  name       = var.name
  subnet_ids = var.private_subnet_ids
}

resource "aws_db_instance" "registry" {
  identifier     = var.name
  engine         = "postgres"
  engine_version = "18"
  instance_class = var.database_instance_class
  db_name        = "registry"
  username       = "registry"

  # Write-only: AWS gets the value, state and plan do not. It is sent when the version changes, so never after creation.
  password_wo         = var.database_password
  password_wo_version = 1

  storage_type          = "gp3"
  allocated_storage     = 20
  max_allocated_storage = 200
  storage_encrypted     = true
  kms_key_id            = var.kms_key_arn

  db_subnet_group_name   = aws_db_subnet_group.registry.name
  vpc_security_group_ids = [aws_security_group.database.id]
  publicly_accessible    = false

  backup_retention_period = local.backup_days
  copy_tags_to_snapshot   = true

  # A destroy is refused until setup.sh teardown lifts the protection, and even then leaves a snapshot and the backups.
  deletion_protection       = true
  skip_final_snapshot       = false
  final_snapshot_identifier = "${var.name}-final"
  delete_automated_backups  = false
}

resource "aws_s3_bucket" "sessions" {
  bucket = "${var.name}-${data.aws_caller_identity.current.account_id}-${data.aws_region.current.region}"

  # AWS refuses to delete a bucket that holds anything, and the registry always keeps its marker there (ADR 0016).
  force_destroy = false
}

resource "aws_s3_bucket_public_access_block" "sessions" {
  bucket                  = aws_s3_bucket.sessions.id
  block_public_acls       = true
  block_public_policy     = true
  ignore_public_acls      = true
  restrict_public_buckets = true
}

resource "aws_s3_bucket_server_side_encryption_configuration" "sessions" {
  bucket = aws_s3_bucket.sessions.id

  rule {
    bucket_key_enabled = var.kms_key_arn != null

    apply_server_side_encryption_by_default {
      sse_algorithm     = var.kms_key_arn == null ? "AES256" : "aws:kms"
      kms_master_key_id = var.kms_key_arn
    }
  }
}

# A database restored to an earlier time refers to objects the registry has replaced since. Versions keep them for as long as
# the database's backups go back.
resource "aws_s3_bucket_versioning" "sessions" {
  bucket = aws_s3_bucket.sessions.id

  versioning_configuration {
    status = "Enabled"
  }
}

resource "aws_s3_bucket_lifecycle_configuration" "sessions" {
  bucket     = aws_s3_bucket.sessions.id
  depends_on = [aws_s3_bucket_versioning.sessions]

  rule {
    id     = "expire-replaced-objects"
    status = "Enabled"
    filter {}

    noncurrent_version_expiration {
      noncurrent_days = local.backup_days + 1
    }

    expiration {
      expired_object_delete_marker = true
    }
  }
}

resource "aws_s3_bucket_policy" "sessions" {
  bucket     = aws_s3_bucket.sessions.id
  depends_on = [aws_s3_bucket_public_access_block.sessions]

  policy = jsonencode({
    Version = "2012-10-17"
    Statement = [{
      Sid       = "OnlyOverTls"
      Effect    = "Deny"
      Principal = "*"
      Action    = "s3:*"
      Resource  = [aws_s3_bucket.sessions.arn, "${aws_s3_bucket.sessions.arn}/*"]
      Condition = { Bool = { "aws:SecureTransport" = "false" } }
    }]
  })
}
