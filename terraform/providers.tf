variable "environment" {
  description = "Ambiente da fila de integração."
  type        = string
  nullable    = false

  validation {
    condition     = contains(["hom", "prd"], var.environment)
    error_message = "O ambiente deve ser hom ou prd."
  }
}

provider "aws" {
  region              = "us-east-1"
  allowed_account_ids = ["121754142617"]

  default_tags {
    tags = {
      Project     = "mecanica"
      Environment = var.environment
      Component   = "os"
      ManagedBy   = "Terraform"
    }
  }
}
